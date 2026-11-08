using System.Text.Json.Nodes;
using Vn.Authoring.Catalog;

namespace Vn.Authoring.Tests.Catalog;

/// <summary>
/// 카탈로그 툴의 고치기 — 연출 추출기 P4 초안(draft.json)을 그림 없이 고친다. 연산의 뜻은 추출기
/// <c>catalogdraft.DraftEditor</c>(파이썬, tests/test_catalog_draft.py)와 같다.
/// </summary>
public class CatalogDraftTests
{
    private const string Json = """
        {
         "schema": "ked-staging-draft/1", "video": "v.mp4", "videoSize": [1280, 720], "stageBottom": 424,
         "boxProfile": null, "futureField": {"kept": true},
         "lines": [{"index": 0, "background": "bg01", "frame": "frames/l0000.jpg"}, {"index": 1, "background": "bg01"}],
         "backgrounds": [{"key": "bg01", "plate": "bg/bg01.png", "lines": [0, 1], "excluded": false}],
         "observations": [
          {"id": "o1", "line": 0, "time": 1.0, "bbox": [0, 0, 50, 80], "png": "obs/o1.png", "area": 1000, "edge": false, "background": "bg01", "character": "c01", "variant": "a", "emotion": "01", "excluded": false, "representative": false},
          {"id": "o2", "line": 1, "time": 2.0, "bbox": [0, 0, 50, 80], "png": "obs/o2.png", "area": 1200, "edge": false, "background": "bg01", "character": "c01", "variant": "a", "emotion": "01", "excluded": false, "representative": false},
          {"id": "o3", "line": 1, "time": 2.0, "bbox": [0, 0, 50, 80], "png": "obs/o3.png", "area": 900, "edge": true, "background": "bg01", "character": "c01", "variant": "a", "emotion": "02", "excluded": false, "representative": false},
          {"id": "o4", "line": 0, "time": 1.0, "bbox": [0, 0, 50, 80], "png": "obs/o4.png", "area": 800, "edge": false, "background": "bg01", "character": "c02", "variant": "a", "emotion": "01", "excluded": false, "representative": false},
          {"id": "o5", "line": 1, "time": 2.0, "bbox": [0, 0, 50, 80], "png": "obs/o5.png", "area": 700, "edge": false, "background": "bg01", "character": "c02", "variant": "a", "emotion": "02", "excluded": false, "representative": false}
         ]
        }
        """;

    private static CatalogDraft Draft() => CatalogDraft.FromJson(Json, "draft.json");

    private static IEnumerable<string> Emotions(CatalogDraft d, string character, string variant = "a")
        => d.Groups().Where(g => g.Character == character && g.Variant == variant).Select(g => g.Emotion);

    [Fact]
    public void 이름은_규칙을_지키고_겹치면_합치기를_쓰라고_한다()
    {
        CatalogDraft d = Draft();
        d.RenameCharacter("c01", "Harin");
        Assert.Equal(new[] { "c02", "harin" }, d.Characters());
        Assert.Throws<CatalogDraftException>(() => d.RenameCharacter("c02", "harin"));
        Assert.Throws<CatalogDraftException>(() => d.RenameCharacter("c02", "2bad"));
    }

    [Fact]
    public void 같은_인물로_합치면_표정_번호를_뒤로_이어_붙인다()
    {
        CatalogDraft d = Draft();
        d.MergeCharacters("c02", "c01");
        Assert.Equal(new[] { "01", "02", "03", "04" }, Emotions(d, "c01"));
    }

    [Fact]
    public void 변형으로_합치면_표정_번호는_그대로다()
    {
        CatalogDraft d = Draft();
        d.MergeCharacters("c02", "c01", "b");
        Assert.Equal(new[] { "01", "02" }, Emotions(d, "c01", "b"));
        Assert.Throws<CatalogDraftException>(() => d.MergeCharacters("c01", "c03", "bb"));
    }

    [Fact]
    public void 옮기기_빼기_대표_되돌리기()
    {
        CatalogDraft d = Draft();
        Assert.Equal("03", d.Move(new[] { "o2" }, "c01", "a"));
        d.Exclude(new[] { "o1" });
        Assert.Equal(new[] { "o1" }, d.Excluded.Select(o => o.Id));
        Assert.Equal("o3", d.Representative("c01", "a", "02")!.Id);   // 대표가 없으면 가장 넓은 조각
        d.SetRepresentative("o3");
        Assert.True(d.Find("o3").IsRepresentative);
        Assert.True(d.Undo());
        Assert.True(d.Undo());
        Assert.Empty(d.Excluded);
        Assert.True(d.Undo());
        Assert.Equal("01", d.Find("o2").Emotion);
        Assert.False(d.Undo());
    }

    [Fact]
    public void 배경_이름은_줄과_조각에도_따라가고_모르는_필드는_남는다()
    {
        CatalogDraft d = Draft();
        d.RenameBackground("bg01", "classroom");
        JsonObject saved = (JsonObject)JsonNode.Parse(d.ToJson())!;
        Assert.Equal("classroom", (string?)saved["backgrounds"]![0]!["key"]);
        Assert.All(saved["lines"]!.AsArray(), l => Assert.Equal("classroom", (string?)l!["background"]));
        Assert.All(saved["observations"]!.AsArray(), o => Assert.Equal("classroom", (string?)o!["background"]));
        Assert.True((bool?)saved["futureField"]!["kept"]);
        Assert.Equal("frames/l0000.jpg", d.FrameOf(0));
        Assert.Null(d.FrameOf(1));
    }

    [Fact]
    public void 다른_스키마는_읽지_않는다()
    {
        string path = Path.Combine(Path.GetTempPath(), $"draft-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, Json.Replace("ked-staging-draft/1", "other/1"));
        try
        {
            Assert.Throws<CatalogDraftException>(() => CatalogDraft.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
