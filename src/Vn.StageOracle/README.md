# Vn.StageOracle — ked-stage-oracle

연출 추출기([ked-staging-extractor](https://github.com/123456789qwaszx/ked-staging-extractor))의 오라클입니다.
"이 커맨드면 화면에 무엇이 어디에 있나"를 답합니다.

계산은 새로 쓰지 않습니다:

- 무대 상태: 코어 `StageReducer` (이 저장소가 반입한 `Ked.Presentation.Core`)
- 화면 투영: `StageSceneComposer.TryProjectSlotImage` · 그리기 순서 `OrderForDrawing` (프리뷰와 같은 함수)
- 튜닝 읽기: `RuntimeTuningLibrary.Load`
- mirror(코어 밖): `MiniStageFold.ResolveMirror`
- 줄 안의 시간 축(`timeline`): 트윈은 `StageMotionPlan.ApplyAt`, 시간 · 이징 인자는 기본 카탈로그(`CommandText.Parse`),
  이징 값은 코어 `EaseFunctions`, 모션 재생 중 값은 코어 `MotionMath.Compose`(호스트 샘플러와 같은 함수). 여기서 하는 일은
  대기(`pause` · `Nfr`)로 늦춰지는 시작 시각, 페이드 투명도, 모션 채널을 노드에 얹는 것뿐이다(`LineTimeline`).

```powershell
dotnet build src\Vn.StageOracle -c Release
dotnet src\Vn.StageOracle\bin\Release\net10.0\ked-stage-oracle.dll selftest --tuning <runtime>\ExportedTuning <file.yarn>...
```

프로토콜은 추출기 저장소의 `docs/oracle-protocol.md`에 있습니다.
