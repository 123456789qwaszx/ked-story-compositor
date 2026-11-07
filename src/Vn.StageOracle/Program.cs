using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ked.Presentation.Core;

namespace Vn.StageOracle;

/// <summary>
/// ked-stage-oracle — 연출 추출기의 오라클.
///
/// <code>
/// ked-stage-oracle serve    --tuning &lt;ExportedTuning&gt; [--motions &lt;motions.json&gt;]
/// ked-stage-oracle groups   &lt;file.yarn&gt;
/// ked-stage-oracle fold     --tuning &lt;dir&gt; [--motions &lt;file&gt;] [--continuous] &lt;file.yarn&gt;...
/// ked-stage-oracle selftest --tuning &lt;dir&gt; [--motions &lt;file&gt;] &lt;file.yarn&gt;...
/// </code>
///
/// serve는 표준 입력으로 JSON 요청을 한 줄에 하나씩 받고, 같은 순서로 한 줄에 하나씩 답한다.
/// 요청: <c>{"id":1,"op":"ping"|"groups"|"foldYarn"|"fold"|"timeline"|"commands", …}</c> — 형식은 docs/oracle-protocol.md(추출기 저장소).
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions Indented = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public const string ProtocolVersion = "2";

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);

        if (args.Length == 0)
        {
            Console.Error.WriteLine("사용법: ked-stage-oracle serve|groups|fold|selftest … (Program.cs 머리 주석 참조)");
            return 2;
        }

        try
        {
            var options = Options.Parse(args.Skip(1));
            return args[0] switch
            {
                "serve" => Serve(options),
                "groups" => PrintJson(Groups(ReadText(options.Single("yarn 파일")), options.Single("yarn 파일"))),
                "fold" => PrintJson(FoldYarn(
                    Open(options),
                    options.Positional.Select(path => (ReadText(path), path)).ToList(),
                    null,
                    continuous: options.Has("--continuous"))),
                "selftest" => SelfTest(options),
                _ => Fail($"모르는 명령: {args[0]}"),
            };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException)
        {
            return Fail(exception.Message);
        }
    }

    // ── serve ───────────────────────────────────────────────────────

    private static int Serve(Options options)
    {
        OracleSession session = Open(options);
        foreach (string problem in session.Problems)
        {
            Console.Error.WriteLine($"[oracle] {problem}");
        }

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonObject response;
            JsonNode? id = null;
            try
            {
                JsonObject request = JsonNode.Parse(line)?.AsObject()
                    ?? throw new ArgumentException("요청이 JSON 객체가 아니다.");
                id = request["id"]?.DeepClone();
                response = Handle(session, request);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException
                                                  or InvalidOperationException or IOException or KeyNotFoundException)
            {
                response = new JsonObject { ["ok"] = false, ["error"] = exception.Message };
            }

            response["id"] = id;
            Console.Out.WriteLine(response.ToJsonString(Compact));
            Console.Out.Flush();
        }

        return 0;
    }

    private static JsonObject Handle(OracleSession session, JsonObject request)
    {
        string op = (string?)request["op"] ?? throw new ArgumentException("op가 없다.");
        switch (op)
        {
            case "ping":
                return new JsonObject
                {
                    ["ok"] = true,
                    ["protocol"] = ProtocolVersion,
                    ["width"] = session.Width,
                    ["height"] = session.Height,
                    ["problems"] = new JsonArray(session.Problems.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
                };
            case "groups":
            {
                (string text, string source) = TextOf(request);
                JsonObject result = Groups(text, source);
                result["ok"] = true;
                return result;
            }

            case "foldYarn":
            {
                // 여러 파일을 재생 순서대로 줄 수 있다 — continuous면 노드 경계에서 무대를 비우지 않는다
                // (에피소드가 이어지며 앞 노드의 slot · cast를 그대로 쓰는 대본이 있다).
                var sources = new List<(string Text, string Source)>();
                if (request["paths"] is JsonArray paths)
                {
                    sources.AddRange(paths.Select(p => (string?)p ?? "").Select(p => (ReadText(p), p)));
                }
                else
                {
                    sources.Add(TextOf(request));
                }

                JsonObject result = FoldYarn(
                    session, sources, (string?)request["node"], continuous: (bool?)request["continuous"] ?? false);
                result["ok"] = true;
                return result;
            }

            case "fold":
            {
                JsonObject result = FoldLines(session, request["lines"]?.AsArray()
                    ?? throw new ArgumentException("lines가 없다."));
                result["ok"] = true;
                return result;
            }

            case "commands":
            {
                // 커맨드 카탈로그(컴포지터 기본 정의 — 런타임 등록 표와 교차 검증된 데이터): 이름 · 파라미터(순서 = 인자 자리).
                // 추출기는 시간 · 이징 인자 자리를 여기서 찾는다(파서 표를 베끼지 않는다).
                var commands = new JsonArray();
                foreach (Vn.Authoring.Definition.PresentationCommandDefinition definition in
                         Vn.Authoring.Definition.PresentationCommandCatalog.Default.Definitions)
                {
                    commands.Add(new JsonObject
                    {
                        ["id"] = definition.Id,
                        ["name"] = definition.OutputCommandName,
                        ["parameters"] = new JsonArray(definition.Parameters.Select(parameter => (JsonNode?)new JsonObject
                        {
                            ["name"] = parameter.Name,
                            ["type"] = parameter.Type,
                            ["required"] = parameter.Required,
                            ["default"] = parameter.Default,
                        }).ToArray()),
                    });
                }

                return new JsonObject { ["ok"] = true, ["commands"] = commands };
            }

            case "timeline":
            {
                // 줄 하나의 시간 축 — lines를 처음 상태에서 접되 line번째 줄은 times(줄 머리부터 초)마다 스냅샷을 뜬다.
                JsonArray lines = request["lines"]?.AsArray() ?? throw new ArgumentException("lines가 없다.");
                int line = (int?)request["line"] ?? lines.Count - 1;
                double[] times = request["times"]?.AsArray().Select(t => (double?)t ?? 0).ToArray() ?? [];
                JsonObject result = LineTimeline.Build(session, lines, line, times);
                result["ok"] = true;
                return result;
            }

            default:
                throw new ArgumentException($"모르는 op: {op}");
        }
    }

    private static (string Text, string Source) TextOf(JsonObject request)
    {
        if ((string?)request["text"] is { } text)
        {
            return (text, (string?)request["source"] ?? "request");
        }

        string path = (string?)request["path"] ?? throw new ArgumentException("text나 path가 있어야 한다.");
        return (ReadText(path), path);
    }

    // ── 줄 묶음 · 접기 ─────────────────────────────────────────────

    /// <summary>yarn 원문 → 노드별 줄 묶음. 해석은 코어 YarnCommandTextExtractor 한 곳이다.</summary>
    public static JsonObject Groups(string text, string source)
    {
        var warnings = new List<string>();
        List<YarnNodeGroups> nodes = YarnCommandTextExtractor.ExtractNodes(text, source, warnings);
        var nodesJson = new JsonArray();
        foreach (YarnNodeGroups node in nodes)
        {
            var groups = new JsonArray();
            foreach (YarnLineGroup group in node.Groups)
            {
                groups.Add(new JsonObject
                {
                    ["text"] = group.LineText,
                    ["lineId"] = group.LineId,
                    ["commands"] = CommandsJson(group.Commands),
                });
            }

            nodesJson.Add(new JsonObject { ["name"] = node.NodeName, ["groups"] = groups });
        }

        return new JsonObject
        {
            ["nodes"] = nodesJson,
            ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
        };
    }

    /// <summary>
    /// yarn 원문을 접고, 줄 묶음마다(= 그 대사가 보일 때) 스냅샷을 뜬다. 노드마다 처음 상태에서 시작하되,
    /// <paramref name="continuous"/>면 주어진 순서대로 한 무대에서 이어 접는다(녹화한 재생 경로를 따라갈 때).
    /// </summary>
    public static JsonObject FoldYarn(
        OracleSession session,
        IReadOnlyList<(string Text, string Source)> sources,
        string? nodeFilter,
        bool continuous)
    {
        var warnings = new List<string>();
        var nodes = new List<(YarnNodeGroups Node, string Source)>();
        foreach ((string text, string source) in sources)
        {
            nodes.AddRange(YarnCommandTextExtractor.ExtractNodes(text, source, warnings).Select(n => (n, source)));
        }

        var nodesJson = new JsonArray();
        FoldRun? shared = continuous ? session.BeginFold() : null;
        foreach ((YarnNodeGroups node, string source) in nodes)
        {
            if (nodeFilter is not null && !string.Equals(node.NodeName, nodeFilter, StringComparison.Ordinal))
            {
                continue;
            }

            FoldRun run = shared ?? session.BeginFold();
            var lines = new JsonArray();
            for (int i = 0; i < node.Groups.Count; i++)
            {
                YarnLineGroup group = node.Groups[i];
                foreach (StageCommand command in group.Commands)
                {
                    run.Apply(command.Name, command.Args, command.Source ?? source);
                }

                lines.Add(new JsonObject
                {
                    ["index"] = i,
                    ["text"] = group.LineText,
                    ["lineId"] = group.LineId,
                    ["commands"] = CommandsJson(group.Commands),
                    ["snapshot"] = run.Snapshot(),
                });
            }

            nodesJson.Add(new JsonObject { ["name"] = node.NodeName, ["source"] = source, ["lines"] = lines });
        }

        return new JsonObject
        {
            ["width"] = session.Width,
            ["height"] = session.Height,
            ["nodes"] = nodesJson,
            ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
        };
    }

    /// <summary>
    /// 커맨드 열을 처음 상태에서 접는다 — <c>lines: [{commands: [{name, args}]}]</c>. 줄마다 스냅샷.
    /// 추출기가 후보 커맨드를 시험할 때 쓰는 길이다(요청마다 처음부터 — 상태를 남기지 않는다).
    /// </summary>
    public static JsonObject FoldLines(OracleSession session, JsonArray lines)
    {
        FoldRun run = session.BeginFold();
        var snapshots = new JsonArray();
        int index = 0;
        foreach (JsonNode? line in lines)
        {
            JsonArray commands = line?["commands"]?.AsArray() ?? new JsonArray();
            foreach (JsonNode? command in commands)
            {
                string name = (string?)command?["name"] ?? throw new ArgumentException("커맨드에 name이 없다.");
                string[] args = command?["args"]?.AsArray().Select(a => (string?)a ?? "").ToArray() ?? Array.Empty<string>();
                run.Apply(name, args, $"line{index}");
            }

            snapshots.Add(run.Snapshot());
            index++;
        }

        return new JsonObject { ["snapshots"] = snapshots };
    }

    private static JsonArray CommandsJson(IEnumerable<StageCommand> commands)
    {
        var array = new JsonArray();
        foreach (StageCommand command in commands)
        {
            array.Add(new JsonObject
            {
                ["name"] = command.Name,
                ["args"] = new JsonArray(command.Args.Select(arg => (JsonNode?)JsonValue.Create(arg)).ToArray()),
            });
        }

        return array;
    }

    // ── selftest ────────────────────────────────────────────────────

    /// <summary>
    /// 튜닝과 yarn 파일들로 오라클이 끝까지 도는지 본다 — 줄 수, 슬롯 수, 크기 0인 그림, 코어가 못 접은 커맨드(이름별).
    /// 폴드 어휘 밖(화면 효과 · 오디오 · tx · 대사창)이 Unhandled로 남는 것은 정상이다.
    /// </summary>
    private static int SelfTest(Options options)
    {
        OracleSession session = Open(options);
        Console.WriteLine($"튜닝: {session.Library.Summary}");
        foreach (string problem in session.Problems)
        {
            Console.WriteLine($"  주의: {problem}");
        }

        int failures = 0;
        var unhandledByName = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (string path in options.Positional)
        {
            JsonObject folded = FoldYarn(session, [(ReadText(path), path)], null, continuous: false);
            int lines = 0, quads = 0, empty = 0;
            foreach (JsonNode? node in folded["nodes"]!.AsArray())
            {
                foreach (JsonNode? line in node!["lines"]!.AsArray())
                {
                    lines++;
                    JsonObject snapshot = line!["snapshot"]!.AsObject();
                    foreach (JsonNode? slot in snapshot["slots"]!.AsArray())
                    {
                        if (slot!["bounds"] is JsonArray bounds)
                        {
                            quads++;
                            if ((double)bounds[2]! <= 0 || (double)bounds[3]! <= 0)
                            {
                                empty++;
                            }
                        }
                    }

                    foreach (JsonNode? entry in snapshot["unhandled"]!.AsArray())
                    {
                        string name = (string)entry!["name"]!;
                        unhandledByName[name] = unhandledByName.GetValueOrDefault(name) + 1;
                    }
                }
            }

            failures += empty;
            Console.WriteLine($"{Path.GetFileName(path)}: 줄 {lines} · 그림 위치 {quads} · 크기 0 {empty}");
        }

        Console.WriteLine("코어가 접지 않은 커맨드: " +
            (unhandledByName.Count == 0 ? "없음" : string.Join(", ", unhandledByName.Select(p => $"{p.Key}×{p.Value}"))));
        Console.WriteLine(failures == 0 ? "selftest: 통과" : $"selftest: 실패 {failures}");
        return failures == 0 ? 0 : 1;
    }

    // ── 공용 ────────────────────────────────────────────────────────

    private static OracleSession Open(Options options)
        => OracleSession.Open(
            options.Get("--tuning") ?? throw new ArgumentException("--tuning <ExportedTuning 폴더>가 필요하다."),
            options.Get("--motions"));

    private static string ReadText(string path)
    {
        if (!File.Exists(path))
        {
            throw new IOException($"파일이 없다: {path}");
        }

        return File.ReadAllText(path, new UTF8Encoding(false));
    }

    private static int PrintJson(JsonObject json)
    {
        Console.Out.WriteLine(json.ToJsonString(Indented));
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"ked-stage-oracle: {message}");
        return 1;
    }

    private sealed class Options
    {
        private readonly Dictionary<string, string> _named = new(StringComparer.Ordinal);

        public List<string> Positional { get; } = new();

        public static Options Parse(IEnumerable<string> args)
        {
            var options = new Options();
            using IEnumerator<string> it = args.GetEnumerator();
            while (it.MoveNext())
            {
                string current = it.Current;
                if (Flags.Contains(current))
                {
                    options._named[current] = "true";
                }
                else if (current.StartsWith("--", StringComparison.Ordinal))
                {
                    options._named[current] = it.MoveNext()
                        ? it.Current
                        : throw new ArgumentException($"{current} 뒤에 값이 없다.");
                }
                else
                {
                    options.Positional.Add(current);
                }
            }

            return options;
        }

        /// <summary>값 없이 쓰는 스위치.</summary>
        private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "--continuous" };

        public bool Has(string name) => _named.ContainsKey(name);

        public string? Get(string name) => _named.TryGetValue(name, out string? value) ? value : null;

        public string Single(string what)
            => Positional.Count == 1 ? Positional[0] : throw new ArgumentException($"{what} 하나가 필요하다.");
    }
}
