using System.Text.Json.Nodes;
using Ked.Presentation.Core;
using Vn.Authoring.Assets;
using Vn.Authoring.Flow;

namespace Vn.StageOracle;

/// <summary>
/// 오라클 한 벌 — 런타임 튜닝 덤프를 읽고, 커맨드 열을 접어 줄마다 "화면에 무엇이 어디에 있나"를 낸다.
///
/// 계산은 전부 남의 것이다:
/// <list type="bullet">
/// <item>무대 상태: 코어 <see cref="StageReducer"/> (런타임 · 컴포지터와 같은 사본)</item>
/// <item>화면 투영: <see cref="StageSceneComposer.TryProjectSlotImage"/> (컴포지터 프리뷰와 같은 함수)</item>
/// <item>튜닝 읽기: <see cref="RuntimeTuningLibrary.Load"/> (컴포지터와 같은 로더)</item>
/// </list>
/// 여기서 직접 하는 일은 하나뿐이다 — 코어 상태에 없는 <b>표정 · 배경 그림의 이름</b>을 커맨드 인자에서 따라간다.
/// 코어가 "표정은 상태가 아니다"라고 정했기 때문이다(StageReducer.Portrait). 인자 자리와 생략값은 코어의 것과 같다.
/// </summary>
public sealed class OracleSession
{
    private OracleSession(RuntimeTuningLibrary library, StageReducerTuning tuning, List<string> problems)
    {
        Library = library;
        Tuning = tuning;
        Problems = problems;
        Width = tuning.BaseResolution.X;
        Height = tuning.BaseResolution.Y;
    }

    public RuntimeTuningLibrary Library { get; }

    public StageReducerTuning Tuning { get; }

    public double Width { get; }

    public double Height { get; }

    public IReadOnlyList<string> Problems { get; }

    public LayerProfileCurve Curve => Library.LayerProfile;

    /// <param name="tuningDirectory">런타임의 <c>ExportedTuning</c> 폴더.</param>
    /// <param name="motionsPath">
    /// motions.json 경로(선택). 컴포지터 규약은 튜닝 폴더 안의 같은 이름 파일이다 — 거기 없을 때만 이것을 읽는다.
    /// </param>
    public static OracleSession Open(string tuningDirectory, string? motionsPath)
    {
        RuntimeTuningLibrary library = RuntimeTuningLibrary.Load(tuningDirectory, (1920, 1080));
        if (library.Tuning is not { } tuning)
        {
            throw new InvalidOperationException(
                "튜닝을 읽지 못했습니다: " + string.Join(" / ", library.Problems));
        }

        var problems = new List<string>(library.Problems);
        bool hasMotions = tuning.Motions is { Count: > 0 };
        if (!hasMotions && motionsPath is not null)
        {
            if (!File.Exists(motionsPath))
            {
                problems.Add($"motions.json이 없습니다: {motionsPath}");
            }
            else
            {
                tuning.Motions = MotionLibraryJson.Parse(
                    File.ReadAllText(motionsPath),
                    Path.GetFileName(motionsPath),
                    CharacterRigNodeIds(tuning.RigSchemas),
                    problems);
            }
        }

        return new OracleSession(library, tuning, problems);
    }

    public FoldRun BeginFold() => new(this);

    /// <summary>컴포지터 RuntimeTuningLibrary와 같은 규칙 — 캐릭터 리그 스키마의 노드 id 집합.</summary>
    private static HashSet<string>? CharacterRigNodeIds(RigSchemasFileDto? rigSchemas)
    {
        RigSchemaRigDto? character = rigSchemas?.rigs?.FirstOrDefault(rig =>
            string.Equals(rig?.rigKind, "character", StringComparison.Ordinal));
        return character?.nodes?
            .Where(node => !string.IsNullOrEmpty(node?.id))
            .Select(node => node.id)
            .ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>
/// 접기 한 번 — 처음 상태에서 커맨드를 차례로 접고, 원하는 때 그 시점의 화면 스냅샷을 뜬다.
/// 스냅샷은 정착 상태(트윈이 모두 끝난 뒤)다. 줄 안의 시간 축은 <see cref="LineTimeline"/>이 이것을 복제해 낸다.
/// </summary>
public sealed class FoldRun
{
    private const string ImageNode = "CharacterPortraitSprite_Image";

    private readonly OracleSession _session;
    private readonly Dictionary<string, string> _emotionBySlot = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _spriteBySlot = new(StringComparer.Ordinal);
    private readonly HashSet<string> _backgroundSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _mirrorBySlot = new(StringComparer.Ordinal);
    private StageState _state;
    private int _unhandledReported;

    internal FoldRun(OracleSession session)
    {
        _session = session;
        _state = StageReducer.CreateInitialState(session.Tuning);
    }

    private FoldRun(FoldRun source)
    {
        _session = source._session;
        _emotionBySlot = new Dictionary<string, string>(source._emotionBySlot, StringComparer.Ordinal);
        _spriteBySlot = new Dictionary<string, string>(source._spriteBySlot, StringComparer.Ordinal);
        _backgroundSlots = new HashSet<string>(source._backgroundSlots, StringComparer.Ordinal);
        _mirrorBySlot = new Dictionary<string, bool>(source._mirrorBySlot, StringComparer.Ordinal);
        _state = source._state.Clone();
        _unhandledReported = source._unhandledReported;
    }

    /// <summary>지금까지 접은 것을 그대로 복제한다 — 줄 안의 여러 순간을 같은 출발점에서 뜰 때.</summary>
    public FoldRun Clone() => new(this);

    /// <summary>코어 상태를 제자리에서 고친다 — 시간 축이 트윈 중간값을 써 넣을 때만 쓴다.</summary>
    public void Mutate(Action<StageState> change) => change(_state);

    public StageState State => _state;

    /// <summary>커맨드 하나를 접는다. 코어가 받았으면 true(새 Unhandled가 없다).</summary>
    public bool Apply(string name, IReadOnlyList<string> args, string source)
    {
        int before = _state.Unhandled.Count;
        var command = new StageCommand(name, args.ToArray(), source);
        _state = StageReducer.Apply(_state, command, _session.Tuning);
        bool handled = _state.Unhandled.Count == before;
        if (handled)
        {
            TrackIdentity(command);
        }
        else if (string.Equals(command.Name, "mirror", StringComparison.Ordinal) &&
                 Resolve(command.Arg(0)) is { } mirrored)
        {
            // 코어가 아직 mirror를 접지 않는다(Unhandled "이관되지 않은 커맨드"). 화면에는 보이므로
            // 컴포지터 프리뷰와 같은 규칙(MiniStageFold.ResolveMirror)으로 따라간다.
            _mirrorBySlot[mirrored] = MiniStageFold.ResolveMirror(
                command.Arg(1), _mirrorBySlot.GetValueOrDefault(mirrored));
        }

        return handled;
    }

    /// <summary>
    /// 코어 상태에 없는 이름 축 — 표정과 배경 그림. 인자 자리 · 생략값은 코어 리듀서와 같다:
    /// cast(slot, char, variant="a", emotion="1") · show(target, face="e1") · face/face_swap(target, emotion) ·
    /// bg_spawn(key, sprite, …) · bg_sprite(key, sprite).
    /// </summary>
    private void TrackIdentity(in StageCommand command)
    {
        switch (command.Name)
        {
            case "slot":
                _backgroundSlots.Remove(command.Arg(0) ?? "");
                break;
            case "cast":
                SetEmotion(command.Arg(0), command.Arg(3, "1"));
                break;
            case "show":
                SetEmotion(Resolve(command.Arg(0)), PortraitKeyNormalizer.ParseShowFaceAlias(command.Arg(1, "e1")));
                break;
            case "face":
            case "face_swap":
                SetEmotion(Resolve(command.Arg(0)), command.Arg(1));
                break;
            case "bg_spawn":
                if (command.Arg(0) is { } spawned)
                {
                    _backgroundSlots.Add(spawned);
                    _spriteBySlot[spawned] = command.Arg(1) ?? "";
                }

                break;
            case "bg_sprite":
                if (Resolve(command.Arg(0)) is { } background)
                {
                    _spriteBySlot[background] = command.Arg(1, "") ?? "";
                }

                break;
        }
    }

    private string? Resolve(string? roleKey)
        => roleKey is not null && _state.TryResolveSlot(roleKey, out string slotKey) ? slotKey : null;

    private void SetEmotion(string? slotKey, string? emotion)
    {
        if (slotKey is null)
        {
            return;
        }

        _emotionBySlot[slotKey] = PortraitKeyNormalizer.EmotionCode(emotion ?? "");
    }

    /// <summary>지금 상태의 화면 스냅샷. 직전 스냅샷 이후 새로 생긴 Unhandled만 담는다.</summary>
    public JsonObject Snapshot()
    {
        // 그리기 순서(먼 것 먼저) — 컴포지터 프리뷰와 같은 StageSceneComposer.OrderForDrawing.
        var slots = new JsonArray();
        foreach (string slotKey in StageSceneComposer.OrderForDrawing(_state.Slots, key => key, _state))
        {
            slots.Add(SlotSnapshot(slotKey));
        }

        ShotIntentState shot = _state.Shot;
        ShotLayoutMath.SolveCamera(in shot, out float cameraScale, out Vec2 pan);

        var unhandled = new JsonArray();
        for (int i = _unhandledReported; i < _state.Unhandled.Count; i++)
        {
            UnhandledCommand entry = _state.Unhandled[i];
            unhandled.Add(new JsonObject
            {
                ["name"] = entry.Command.Name,
                ["args"] = new JsonArray(entry.Command.Args.Select(arg => (JsonNode?)JsonValue.Create(arg)).ToArray()),
                ["source"] = entry.Command.Source,
                ["reason"] = entry.Reason,
            });
        }

        _unhandledReported = _state.Unhandled.Count;

        return new JsonObject
        {
            ["slots"] = slots,
            ["shot"] = new JsonObject
            {
                ["zoom"] = Round(shot.Zoom),
                ["pan"] = Pair(shot.PanInRigSpace.X, shot.PanInRigSpace.Y),
                ["focus"] = Pair(shot.FocusPointInRigSpace.X, shot.FocusPointInRigSpace.Y),
                ["cameraScale"] = Round(cameraScale),
                ["cameraPan"] = Pair(pan.X, pan.Y),
            },
            ["unhandled"] = unhandled,
        };
    }

    private JsonObject SlotSnapshot(string slotKey)
    {
        bool background = _backgroundSlots.Contains(slotKey);
        var json = new JsonObject
        {
            ["key"] = slotKey,
            ["background"] = background,
        };

        if (background)
        {
            json["sprite"] = _spriteBySlot.TryGetValue(slotKey, out string? sprite) ? sprite : null;
        }
        else
        {
            json["character"] = _state.TryGetCharacter(slotKey, out string character) ? character : null;
            json["variant"] = _state.GetVariant(slotKey);
            json["emotion"] = _emotionBySlot.TryGetValue(slotKey, out string? emotion) ? emotion : null;
        }

        if (_state.TryGetAttachment(slotKey, out SlotAttachment attachment))
        {
            json["stage"] = attachment.StageKey;
            json["layer"] = attachment.LayerKey;
            json["layerDepth"] = Round(attachment.LayerDepth);
        }

        json["depthScale"] = Round(DepthScale(slotKey));
        json["alpha"] = Round(EffectiveAlpha(slotKey));

        float? aspect = SpriteAspect(slotKey, background);
        if (aspect is { } known)
        {
            json["spriteAspect"] = Round(known);
        }

        // rect = RectTransform의 네 모서리, quad = 실제로 그려지는 그림(preserveAspect)의 네 모서리.
        if (StageSceneComposer.TryProjectSlotImage(
                _state, slotKey, _session.Width, _session.Height, _session.Curve, out StageQuad rectQuad))
        {
            StageRect rectBounds = rectQuad.Bounds;
            json["rect"] = new JsonArray(Round(rectBounds.X), Round(rectBounds.Y), Round(rectBounds.Width), Round(rectBounds.Height));
        }

        if (aspect is not null && StageSceneComposer.TryProjectSlotImage(
                _state, slotKey, _session.Width, _session.Height, _session.Curve, out StageQuad quad, aspect))
        {
            json["quad"] = new JsonArray(
                Pair(quad.BottomLeft.X, quad.BottomLeft.Y),
                Pair(quad.BottomRight.X, quad.BottomRight.Y),
                Pair(quad.TopLeft.X, quad.TopLeft.Y),
                Pair(quad.TopRight.X, quad.TopRight.Y));
            StageRect bounds = quad.Bounds;
            json["bounds"] = new JsonArray(Round(bounds.X), Round(bounds.Y), Round(bounds.Width), Round(bounds.Height));

            // 캔버스는 y가 아래로 자란다 — 로컬 (우-좌, 위-아래) 두 변의 행렬식이 양수면 좌우가 뒤집혔다.
            double ax = quad.BottomRight.X - quad.BottomLeft.X, ay = quad.BottomRight.Y - quad.BottomLeft.Y;
            double bx = quad.TopLeft.X - quad.BottomLeft.X, by = quad.TopLeft.Y - quad.BottomLeft.Y;
            bool flipped = ax * by - ay * bx > 0;
            bool toolMirror = _mirrorBySlot.GetValueOrDefault(slotKey);
            // quad는 코어가 접은 축만 담는다. mirror(코어 밖)는 그림 중심 기준 좌우 반전이라 quad를 바꾸지 않고
            // 그림만 뒤집는다 — 그릴 때는 toolMirror를 보고, 보이는 결과는 mirrored다.
            json["toolMirror"] = toolMirror;
            json["mirrored"] = flipped != toolMirror;
        }

        return json;
    }

    /// <summary>그림의 종횡비 — 코어가 사이징에 쓰는 치수 덤프에서 같은 키로 찾는다(초상 · 배경).</summary>
    private float? SpriteAspect(string slotKey, bool background)
    {
        if (background)
        {
            return _spriteBySlot.TryGetValue(slotKey, out string? sprite) &&
                   _session.Tuning.BackgroundDimensions is { } backgrounds &&
                   backgrounds.TryGetAspect(sprite, out float bgAspect, out _)
                ? bgAspect
                : null;
        }

        return _state.TryGetCharacter(slotKey, out string character) &&
               _emotionBySlot.TryGetValue(slotKey, out string? emotion) &&
               _session.Tuning.PortraitDimensions is { } portraits &&
               portraits.TryGetAspect(character, _state.GetVariant(slotKey), emotion, out float aspect, out _)
            ? aspect
            : null;
    }

    private float DepthScale(string slotKey)
        => _state.Nodes.TryGetState(StageState.NodeKeyOf(slotKey, "CharSlot_DepthScale"), out RectNodeState depth)
            ? depth.LocalScale.X
            : 1f;

    /// <summary>그림 노드에서 루트까지 사슬의 α를 곱한다 — 런타임 CanvasGroup이 겹쳐 먹는 것과 같다.</summary>
    private float EffectiveAlpha(string slotKey)
    {
        string? key = StageState.NodeKeyOf(slotKey, ImageNode);
        if (!_state.Nodes.Contains(key))
        {
            return 0f;
        }

        float alpha = 1f;
        while (key is not null)
        {
            alpha *= _state.GetAlpha(key);
            key = _state.Nodes.GetParentKey(key);
        }

        return alpha;
    }

    private static double Round(double value) => Math.Round(value, 3);

    private static JsonArray Pair(double x, double y) => new(Round(x), Round(y));
}
