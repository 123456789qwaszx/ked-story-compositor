using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ked.Presentation.Core;
using Vn.Authoring.Definition;
using Vn.Authoring.Flow;
using Vn.Authoring.Results;

namespace Vn.StageOracle;

/// <summary>
/// 줄 하나의 시간 축 — "줄 머리에서 t초 뒤 화면에 무엇이 어디에 어떤 투명도로 있나".
///
/// 계산은 남의 것이다:
/// <list type="bullet">
/// <item>커맨드 해석(인자 이름 · 생략값 · 시간 · 이징 파라미터): 컴포지터 기본 카탈로그(<see cref="PresentationCommandCatalog.Default"/>)와
/// <see cref="CommandText.Parse"/> — 런타임 등록 표와 교차 검증된 데이터다.</item>
/// <item>노드 · 카메라 트윈(보간 · 이징 · 슬라이드 튐 · 뒤의 것이 이김): <see cref="StageMotionPlan"/> — 컴포지터 프리뷰와 같다.</item>
/// <item>이징 함수: 코어 <see cref="EaseFunctions"/>(런타임과 등가 고정).</item>
/// </list>
/// 여기서 하는 일은 넷이다.
/// <list type="number">
/// <item><b>전경 대기</b>: 런타임은 줄의 커맨드를 줄 머리에서 함께 시작하되, 대기(<c>pause</c> · <c>&lt;&lt;Nfr&gt;&gt;</c>)만
/// 뒤 커맨드를 그만큼 늦춘다(SequencePlayer). 커맨드마다 시작 시각을 매겨 <see cref="StageMotionPlan.ApplyAt"/>에 넘긴다.</item>
/// <item><b>페이드</b>: 투명도는 노드 상태가 아니라서 계획에 실리지 않는다. 런타임 FadeCommandCharR처럼 제 시간 · OutCubic으로 흐른다.</item>
/// <item><b>즉시 커맨드</b>(face · pose · mirror · bg_sprite · 0fr 배치)는 제 시작 시각에 바뀐다 — 그 시각까지의 커맨드만 접은 상태가 바탕이다.</item>
/// <item><b>모션</b>: 폴드는 끝값만 접는다(MotionMath.TargetFor). 재생 중 값은 코어 <see cref="MotionMath.Compose"/>로 뜬다 — 호스트 샘플러와 같은 함수다.</item>
/// </list>
/// </summary>
public static class LineTimeline
{
    private static readonly Regex FrameAlias = new(@"^(\d+)fr$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> FadeCommands = new(StringComparer.Ordinal)
    {
        "fade_in", "fade_out", "fade", "bg_fade_in", "bg_fade_out",
    };

    /// <summary>런타임 FadeCommandCharR의 이징(생략값). 페이드 커맨드에는 이징 인자가 없다.</summary>
    public const EaseKind FadeEase = EaseKind.OutCubic;

    private sealed record Step(
        int Index, string Name, string[] Args, double Start, double Seconds, string? Ease, bool Wait,
        PresentationResultCommand? Parsed, List<(string Key, float From, float To)> Alphas,
        MotionPlayback? Motion = null);

    /// <summary>모션 한 번 — 채널마다 노드 키와 시작값. 재생 중 값은 코어 <see cref="MotionMath.Compose"/>가 낸다.</summary>
    private sealed record MotionPlayback(MotionClip Clip, MotionChannelMode Mode, (string NodeKey, Vec3 Start)[] Channels);

    public static JsonObject Build(OracleSession session, JsonArray lines, int lineIndex, IReadOnlyList<double> times)
    {
        if (lineIndex < 0 || lineIndex >= lines.Count)
        {
            throw new ArgumentException($"line {lineIndex}이 범위 밖이다(줄 {lines.Count}).");
        }

        PresentationCommandCatalog catalog = PresentationCommandCatalog.Default;
        var parsedLines = new List<List<(string Name, string[] Args, PresentationResultCommand? Parsed)>>();
        for (int i = 0; i <= lineIndex; i++)
        {
            var parsed = new List<(string, string[], PresentationResultCommand?)>();
            int j = 0;
            foreach (JsonNode? command in lines[i]?["commands"]?.AsArray() ?? new JsonArray())
            {
                string name = (string?)command?["name"] ?? throw new ArgumentException("커맨드에 name이 없다.");
                string[] args = command?["args"]?.AsArray().Select(a => (string?)a ?? "").ToArray() ?? [];
                parsed.Add((name, args, Parse(catalog, name, args, $"L{i}C{j}")));
                j++;
            }

            parsedLines.Add(parsed);
        }

        // 앞 줄들은 정착까지 접는다.
        FoldRun baseRun = session.BeginFold();
        for (int i = 0; i < lineIndex; i++)
        {
            foreach ((string name, string[] args, _) in parsedLines[i])
            {
                baseRun.Apply(name, args, $"line{i}");
            }
        }

        // 이 줄: 커맨드마다 시작 · 길이 · 이징 · (페이드면) 투명도 전후.
        var steps = new List<Step>();
        double clock = 0;
        FoldRun stepping = baseRun.Clone();
        var line = parsedLines[lineIndex];
        for (int j = 0; j < line.Count; j++)
        {
            (string name, string[] args, PresentationResultCommand? parsed) = line[j];
            double wait = WaitSeconds(catalog, name, args, parsed);
            if (wait >= 0)
            {
                steps.Add(new Step(j, name, args, clock, wait, null, true, parsed, []));
                clock += wait;
                continue;
            }

            var alphas = new List<(string, float, float)>();
            Dictionary<string, float>? before = FadeCommands.Contains(name) ? AlphaMap(stepping) : null;
            MotionPlayback? motion = string.Equals(name, "motion", StringComparison.Ordinal)
                ? MotionOf(session, stepping, args)
                : null;
            stepping.Apply(name, args, $"line{lineIndex}");
            if (before is not null)
            {
                foreach ((string key, float after) in AlphaMap(stepping))
                {
                    float from = before.TryGetValue(key, out float b) ? b : 1f;
                    if (Math.Abs(after - from) > 1e-4f)
                    {
                        alphas.Add((key, from, after));
                    }
                }
            }

            (double seconds, string? ease) = TimingOf(catalog, parsed);
            if (FadeCommands.Contains(name))
            {
                ease = FadeEase.ToString();
            }

            if (motion is not null)
            {
                seconds = motion.Clip.Duration;
                ease = null;
            }

            steps.Add(new Step(j, name, args, clock, seconds, ease, false, parsed, alphas, motion));
        }

        StageMotionPlan? plan = StageMotionPlan.Build(
            catalog,
            [],
            parsedLines.Select((cmds, i) => new MiniStageFoldLine(
                $"L{i}", false, cmds.Where(c => c.Parsed is not null).Select(c => c.Parsed!).ToList())).ToList(),
            line.Where(c => c.Parsed is not null).Select(c => c.Parsed!).ToList(),
            session.Tuning);
        var startById = steps.Where(s => s.Parsed is not null)
            .ToDictionary(s => s.Parsed!.CommandId, s => s.Start, StringComparer.Ordinal);
        var tweenById = plan?.Tweens.ToDictionary(t => t.CommandId, StringComparer.Ordinal)
            ?? new Dictionary<string, MotionTween>(StringComparer.Ordinal);

        var snapshots = new JsonArray();
        foreach (double t in times)
        {
            FoldRun run = baseRun.Clone();
            foreach (Step step in steps)
            {
                if (!step.Wait && step.Start <= t + 1e-9)
                {
                    run.Apply(step.Name, step.Args, $"line{lineIndex}");
                }
            }

            run.Mutate(state =>
            {
                plan?.ApplyAt(state, t, tween => startById.TryGetValue(tween.CommandId, out double s) ? s : 0);
                foreach (Step step in steps)
                {
                    if (step.Alphas.Count == 0 || step.Start > t + 1e-9)
                    {
                        continue;
                    }

                    double progress = step.Seconds <= 0 ? 1 : Math.Clamp((t - step.Start) / step.Seconds, 0, 1);
                    float shaped = EaseFunctions.Evaluate(FadeEase, (float)progress);
                    foreach ((string key, float from, float to) in step.Alphas)
                    {
                        state.SetAlpha(key, from + ((to - from) * shaped));
                    }
                }

                // 모션: 재생 중이면 채널 값을 코어 샘플러로(끝난 뒤는 접은 상태 그대로 — restore는 시작값, commit은 끝값).
                foreach (Step step in steps)
                {
                    if (step.Motion is not { } motion || t < step.Start - 1e-9 || t - step.Start >= motion.Clip.Duration)
                    {
                        continue;
                    }

                    float local = (float)(t - step.Start);
                    for (int c = 0; c < motion.Clip.Channels.Length; c++)
                    {
                        ref readonly MotionChannel channel = ref motion.Clip.Channels[c];
                        (string nodeKey, Vec3 start) = motion.Channels[c];
                        if (state.Nodes.Contains(nodeKey))
                        {
                            state.Apply(TargetAt(channel, nodeKey, MotionMath.Compose(channel, motion.Mode, start, local)));
                        }
                    }
                }
            });
            JsonObject snapshot = run.Snapshot();
            snapshot["time"] = Math.Round(t, 4);
            snapshots.Add(snapshot);
        }

        var schedule = new JsonArray();
        foreach (Step step in steps)
        {
            bool tween = step.Parsed is not null && tweenById.ContainsKey(step.Parsed.CommandId);
            string? ease = tween ? tweenById[step.Parsed!.CommandId].Ease ?? StageMotionPlan.EaseKindOf(null).ToString() : step.Ease;
            schedule.Add(new JsonObject
            {
                ["index"] = step.Index,
                ["name"] = step.Name,
                ["args"] = new JsonArray(step.Args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
                ["start"] = Math.Round(step.Start, 4),
                ["duration"] = Math.Round(step.Seconds, 4),
                ["ease"] = ease,
                ["wait"] = step.Wait,
                ["tween"] = tween,
                ["fade"] = step.Alphas.Count > 0,
            });
        }

        return new JsonObject
        {
            ["schedule"] = schedule,
            ["end"] = Math.Round(steps.Select(s => s.Start + (s.Wait ? 0 : s.Seconds)).DefaultIfEmpty(0).Max(), 4),
            ["snapshots"] = snapshots,
        };
    }

    /// <summary>모션 커맨드(motion slot name mode=relative)를 재생 정보로 — 클립과 채널마다 시작값(접기 직전 상태).</summary>
    private static MotionPlayback? MotionOf(OracleSession session, FoldRun run, string[] args)
    {
        if (args.Length < 2 || session.Tuning.Motions is null ||
            !session.Tuning.Motions.TryGetValue(args[1], out MotionClip? clip) ||
            !MotionModeToken.TryParse(args.Length > 2 ? args[2] : null, out MotionChannelMode mode) ||
            !run.State.TryResolveSlot(args[0], out string slotKey))
        {
            return null;
        }

        var channels = new (string, Vec3)[clip.Channels.Length];
        for (int i = 0; i < clip.Channels.Length; i++)
        {
            string nodeKey = StageState.NodeKeyOf(slotKey, clip.Channels[i].Node);
            Vec3 start = run.State.Nodes.Contains(nodeKey)
                ? MotionMath.StartOf(clip.Channels[i], run.State.Nodes.GetState(nodeKey))
                : default;
            channels[i] = (nodeKey, start);
        }

        return new MotionPlayback(clip, mode, channels);
    }

    /// <summary>채널 값 → 노드 목표. 종류 대응은 코어 <see cref="MotionMath.TargetFor"/>와 같다(위치 · 배율 · 회전).</summary>
    private static NodeTarget TargetAt(in MotionChannel channel, string nodeKey, Vec3 value) => channel.Kind switch
    {
        MotionChannelKind.Position => NodeTarget.AnchoredPosition(nodeKey, value.XY),
        MotionChannelKind.Scale => NodeTarget.LocalScaleXY(nodeKey, value.XY),
        _ => NodeTarget.LocalEuler(nodeKey, value),
    };

    private static PresentationResultCommand? Parse(PresentationCommandCatalog catalog, string name, string[] args, string id)
    {
        CommandTextParseResult result = CommandText.Parse(string.Join(' ', [name, .. args]), catalog);
        return result.Success ? new PresentationResultCommand(id, result.Definition!.Id, result.Arguments!) : null;
    }

    /// <summary>대기면 초(0 이상), 아니면 -1. <c>&lt;&lt;Nfr&gt;&gt;</c>는 이름이 시간이다.</summary>
    private static double WaitSeconds(PresentationCommandCatalog catalog, string name, string[] args, PresentationResultCommand? parsed)
    {
        Match m = FrameAlias.Match(name);
        if (m.Success)
        {
            return DurationToken.FramesToSeconds(float.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.Equals(name, "pause", StringComparison.Ordinal))
        {
            return -1;
        }

        (double seconds, _) = TimingOf(catalog, parsed);
        return seconds;
    }

    /// <summary>카탈로그의 duration · ease 파라미터(타입으로 찾는다 — StageMotionPlan과 같은 규칙).</summary>
    private static (double Seconds, string? Ease) TimingOf(PresentationCommandCatalog catalog, PresentationResultCommand? command)
    {
        if (command is null || catalog.Find(command.DefinitionId) is not { } definition)
        {
            return (0, null);
        }

        string? Value(string? parameterName) =>
            parameterName is null
                ? null
                : command.Arguments.TryGetValue(parameterName, out string? written) && !string.IsNullOrWhiteSpace(written)
                    ? written
                    : definition.FindParameter(parameterName)?.Default;

        string? durationName = definition.Motion?.DurationParameterName ??
            definition.Parameters.FirstOrDefault(p => string.Equals(p.Type, "duration", StringComparison.Ordinal))?.Name;
        string? easeName = definition.Motion?.EaseParameterName ??
            definition.Parameters.FirstOrDefault(p => string.Equals(p.Type, "ease", StringComparison.Ordinal))?.Name;
        double seconds = Value(durationName) is { } token && DurationToken.TryParseSeconds(token, out float parsed) ? parsed : 0;
        string? ease = Value(easeName) ?? definition.Motion?.DefaultEase;
        return (seconds, ease);
    }

    private static Dictionary<string, float> AlphaMap(FoldRun run)
    {
        var map = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (string key in run.State.Nodes.Keys)
        {
            map[key] = run.State.GetAlpha(key);
        }

        return map;
    }
}
