using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vn.Authoring.Catalog;

/// <summary>
/// 연출 추출기(ked-staging-extractor) P4의 카탈로그 초안(<c>draft.json</c>, 스키마 <c>ked-staging-draft/1</c>).
///
/// 추출기의 <c>scan</c>이 다른 게임 영상에서 배경 판 · 인물 조각을 잘라 조각마다 (인물, 변형, 표정) 이름표를
/// 단다. 카탈로그 툴은 사람이 그 이름표를 고치는 창이고, 이 클래스는 그 고치기를 그림 없이 한다.
/// 파일은 추출기의 것이다 — 모르는 필드는 그대로 두고(JsonObject를 직접 고친다), 고친 뒤 추출기의
/// <c>catalog-build</c>가 읽는다. 연산의 뜻은 추출기 <c>catalogdraft.DraftEditor</c>와 같다(계약: 추출기 docs/P4.md).
/// </summary>
public sealed class CatalogDraft
{
    public const string Schema = "ked-staging-draft/1";

    private static readonly Regex NamePattern = new("^[a-z][a-z0-9_]{0,31}$", RegexOptions.CultureInvariant);
    private static readonly Regex VariantPattern = new("^[a-z]$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private JsonObject _root;
    private readonly List<JsonObject> _undo = new();

    private CatalogDraft(JsonObject root, string path)
    {
        _root = root;
        Path = path;
    }

    /// <summary>draft.json 경로. 그림 경로(<c>png</c> · <c>plate</c> · <c>frame</c>)는 이 파일의 폴더 기준이다.</summary>
    public string Path { get; }

    public string Folder => System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path)) ?? ".";

    public bool CanUndo => _undo.Count > 0;

    public static CatalogDraft Load(string path)
    {
        if (Directory.Exists(path))
        {
            path = System.IO.Path.Combine(path, "draft.json");
        }

        JsonObject root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new CatalogDraftException($"초안이 JSON 객체가 아니다: {path}");
        string? schema = root["schema"]?.GetValue<string>();
        if (!string.Equals(schema, Schema, StringComparison.Ordinal))
        {
            throw new CatalogDraftException($"{Schema} 형식이 아니다: '{schema}'");
        }

        return new CatalogDraft(root, path);
    }

    public static CatalogDraft FromJson(string json, string path)
        => new(JsonNode.Parse(json) as JsonObject ?? throw new CatalogDraftException("초안이 JSON 객체가 아니다"), path);

    public string ToJson() => _root.ToJsonString(WriteOptions) + "\n";

    public void Save()
    {
        string temp = Path + ".tmp";
        File.WriteAllText(temp, ToJson());
        File.Move(temp, Path, overwrite: true);
    }

    public string AbsolutePath(string relative)
        => System.IO.Path.IsPathRooted(relative) ? relative : System.IO.Path.GetFullPath(System.IO.Path.Combine(Folder, relative));

    // ── 조회 ──

    private JsonArray ObservationArray => _root["observations"] as JsonArray ?? new JsonArray();

    private JsonArray BackgroundArray => _root["backgrounds"] as JsonArray ?? new JsonArray();

    private JsonArray LineArray => _root["lines"] as JsonArray ?? new JsonArray();

    public IReadOnlyList<DraftObservation> Observations
        => ObservationArray.OfType<JsonObject>().Select(o => new DraftObservation(o)).ToList();

    public IReadOnlyList<DraftObservation> Live => Observations.Where(o => !o.Excluded).ToList();

    public IReadOnlyList<DraftObservation> Excluded => Observations.Where(o => o.Excluded).ToList();

    public IReadOnlyList<DraftBackground> Backgrounds
        => BackgroundArray.OfType<JsonObject>().Select(b => new DraftBackground(b)).ToList();

    /// <summary>줄 번호 → 그 줄 정착 화면 그림(상대 경로, 없으면 null).</summary>
    public string? FrameOf(int line)
        => LineArray.OfType<JsonObject>().FirstOrDefault(l => (int?)l["index"] == line)?["frame"]?.GetValue<string>();

    public IReadOnlyList<string> Characters()
        => Live.Select(o => o.Character).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>(인물, 변형, 표정) 무리 — 이름 순.</summary>
    public IReadOnlyList<DraftGroup> Groups()
        => Live.GroupBy(o => (o.Character, o.Variant, o.Emotion))
            .OrderBy(g => g.Key.Character, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Variant, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Emotion, StringComparer.Ordinal)
            .Select(g => new DraftGroup(g.Key.Character, g.Key.Variant, g.Key.Emotion, g.ToList()))
            .ToList();

    public DraftObservation Find(string id)
        => Observations.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.Ordinal))
           ?? throw new CatalogDraftException($"조각이 없다: {id}");

    public string NextEmotion(string character, string variant)
    {
        var used = Observations.Where(o => o.Character == character && o.Variant == variant)
            .Select(o => int.TryParse(o.Emotion, out int n) ? n : 0).ToHashSet();
        int k = 1;
        while (used.Contains(k))
        {
            k++;
        }

        return Emotion(k.ToString());
    }

    /// <summary>무리의 대표 — 고른 것이 있으면 그것, 없으면 가장 넓게 보인 조각(잘리거나 가린 것이 덜하다).</summary>
    public DraftObservation? Representative(string character, string variant, string emotion)
    {
        var group = Live.Where(o => o.Character == character && o.Variant == variant && o.Emotion == emotion).ToList();
        return group.FirstOrDefault(o => o.IsRepresentative) ?? group.OrderByDescending(o => o.Area).FirstOrDefault();
    }

    // ── 되돌리기 ──

    private void Snapshot()
    {
        _undo.Add((JsonObject)_root.DeepClone());
        if (_undo.Count > 50)
        {
            _undo.RemoveAt(0);
        }
    }

    public bool Undo()
    {
        if (_undo.Count == 0)
        {
            return false;
        }

        _root = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return true;
    }

    // ── 고치기 ──

    public void RenameCharacter(string oldName, string newName)
    {
        string name = CheckName(newName);
        if (name != oldName && Observations.Any(o => o.Character == name))
        {
            throw new CatalogDraftException($"이미 있는 이름이다 — 합치려면 '합치기'를 쓴다: {name}");
        }

        Snapshot();
        foreach (DraftObservation o in Observations.Where(o => o.Character == oldName))
        {
            o.Character = name;
        }
    }

    /// <summary>src를 dst로. asVariant가 없으면 같은 변형으로(표정 번호는 dst 뒤로 이어 붙인다),
    /// 있으면 src의 변형 a를 그 변형으로(옷이 다른 같은 인물 — 표정 번호는 그대로).</summary>
    public void MergeCharacters(string source, string target, string? asVariant = null)
    {
        if (source == target)
        {
            return;
        }

        string? variant = null;
        if (!string.IsNullOrWhiteSpace(asVariant))
        {
            variant = asVariant.Trim().ToLowerInvariant();
            if (!VariantPattern.IsMatch(variant))
            {
                throw new CatalogDraftException($"변형은 영문 소문자 한 자: '{asVariant}'");
            }
        }

        Snapshot();
        var moved = Observations.Where(o => o.Character == source).ToList();
        if (variant is not null)
        {
            foreach (DraftObservation o in moved)
            {
                o.Variant = o.Variant == "a" ? variant : o.Variant;
                o.Character = target;
            }

            return;
        }

        var top = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (DraftObservation o in Observations.Where(o => o.Character == target))
        {
            top[o.Variant] = Math.Max(top.GetValueOrDefault(o.Variant), int.TryParse(o.Emotion, out int n) ? n : 0);
        }

        var remap = new Dictionary<(string, string), string>();
        foreach (DraftObservation o in moved.OrderBy(o => o.Variant, StringComparer.Ordinal).ThenBy(o => o.Emotion, StringComparer.Ordinal))
        {
            if (!remap.TryGetValue((o.Variant, o.Emotion), out string? e))
            {
                top[o.Variant] = top.GetValueOrDefault(o.Variant) + 1;
                e = Emotion(top[o.Variant].ToString());
                remap[(o.Variant, o.Emotion)] = e;
            }

            o.Character = target;
            o.Emotion = e;
        }
    }

    /// <summary>조각들을 (인물, 변형, 표정)으로. 표정이 비면 새 번호. 새 인물 이름도 된다. → 쓴 표정 번호.</summary>
    public string Move(IEnumerable<string> ids, string character, string variant = "a", string? emotion = null)
    {
        string name = CheckName(character);
        string v = string.IsNullOrWhiteSpace(variant) ? "a" : variant.Trim().ToLowerInvariant();
        if (!VariantPattern.IsMatch(v))
        {
            throw new CatalogDraftException($"변형은 영문 소문자 한 자: '{variant}'");
        }

        var targets = ids.Select(Find).ToList();
        Snapshot();
        string e = string.IsNullOrWhiteSpace(emotion) ? NextEmotion(name, v) : Emotion(emotion);
        foreach (DraftObservation o in targets)
        {
            o.Character = name;
            o.Variant = v;
            o.Emotion = e;
            o.IsRepresentative = false;
        }

        return e;
    }

    public void MergeEmotions(string character, string variant, string source, string target)
    {
        string t = Emotion(target);
        Snapshot();
        foreach (DraftObservation o in Observations.Where(o => o.Character == character && o.Variant == variant && o.Emotion == source))
        {
            o.Emotion = t;
            o.IsRepresentative = false;
        }
    }

    public void Exclude(IEnumerable<string> ids, bool excluded = true)
    {
        var targets = ids.Select(Find).ToList();
        Snapshot();
        foreach (DraftObservation o in targets)
        {
            o.Excluded = excluded;
        }
    }

    public void SetRepresentative(string id)
    {
        DraftObservation target = Find(id);
        Snapshot();
        foreach (DraftObservation o in Observations.Where(o =>
                     o.Character == target.Character && o.Variant == target.Variant && o.Emotion == target.Emotion))
        {
            o.IsRepresentative = o.Id == target.Id;
        }
    }

    public void RenameBackground(string oldKey, string newKey)
    {
        string key = CheckName(newKey);
        if (key != oldKey && Backgrounds.Any(b => b.Key == key))
        {
            throw new CatalogDraftException($"이미 있는 배경 이름이다: {key}");
        }

        Snapshot();
        foreach (JsonObject b in BackgroundArray.OfType<JsonObject>().Where(b => (string?)b["key"] == oldKey))
        {
            b["key"] = key;
        }

        foreach (JsonObject l in LineArray.OfType<JsonObject>().Where(l => (string?)l["background"] == oldKey))
        {
            l["background"] = key;
        }

        foreach (DraftObservation o in Observations.Where(o => o.Background == oldKey))
        {
            o.Background = key;
        }
    }

    public void ExcludeBackground(string key, bool excluded = true)
    {
        Snapshot();
        foreach (JsonObject b in BackgroundArray.OfType<JsonObject>().Where(b => (string?)b["key"] == key))
        {
            b["excluded"] = excluded;
        }
    }

    public static string CheckName(string name)
    {
        string n = (name ?? "").Trim().ToLowerInvariant();
        if (!NamePattern.IsMatch(n))
        {
            throw new CatalogDraftException($"이름은 영문 소문자로 시작하고 영문 소문자 · 숫자 · _만 쓴다(32자까지): '{name}'");
        }

        return n;
    }

    public static string Emotion(string code)
    {
        string v = (code ?? "").Trim();
        if (int.TryParse(v, out int n) && n is >= 1 and <= 99)
        {
            return n.ToString("00");
        }

        throw new CatalogDraftException($"표정 번호는 1~99: '{code}'");
    }
}

/// <summary>조각 하나 — 초안 JSON 객체를 직접 읽고 쓴다(모르는 필드는 그대로 남는다).</summary>
public sealed class DraftObservation
{
    private readonly JsonObject _node;

    internal DraftObservation(JsonObject node) => _node = node;

    public string Id => (string?)_node["id"] ?? "";

    public int Line => (int?)_node["line"] ?? 0;

    public double Time => (double?)_node["time"] ?? 0;

    public string Png => (string?)_node["png"] ?? "";

    public long Area => (long?)_node["area"] ?? 0;

    public bool Edge => (bool?)_node["edge"] ?? false;

    public IReadOnlyList<int> Bbox => (_node["bbox"] as JsonArray)?.Select(x => (int?)x ?? 0).ToList() ?? new List<int>();

    public string Background
    {
        get => (string?)_node["background"] ?? "";
        set => _node["background"] = value;
    }

    public string Character
    {
        get => (string?)_node["character"] ?? "";
        set => _node["character"] = value;
    }

    public string Variant
    {
        get => (string?)_node["variant"] ?? "a";
        set => _node["variant"] = value;
    }

    public string Emotion
    {
        get => (string?)_node["emotion"] ?? "01";
        set => _node["emotion"] = value;
    }

    public bool Excluded
    {
        get => (bool?)_node["excluded"] ?? false;
        set => _node["excluded"] = value;
    }

    public bool IsRepresentative
    {
        get => (bool?)_node["representative"] ?? false;
        set => _node["representative"] = value;
    }

    public override string ToString() => $"{Id} {Character}/{Variant}/{Emotion} (줄 {Line})";
}

public sealed class DraftBackground
{
    private readonly JsonObject _node;

    internal DraftBackground(JsonObject node) => _node = node;

    public string Key => (string?)_node["key"] ?? "";

    public string Plate => (string?)_node["plate"] ?? "";

    public bool Excluded => (bool?)_node["excluded"] ?? false;

    public int LineCount => (_node["lines"] as JsonArray)?.Count ?? 0;
}

public sealed record DraftGroup(string Character, string Variant, string Emotion, IReadOnlyList<DraftObservation> Members)
{
    public string Label => $"{Character} / {Variant} / {Emotion}  ({Members.Count})";
}

public sealed class CatalogDraftException(string message) : Exception(message);
