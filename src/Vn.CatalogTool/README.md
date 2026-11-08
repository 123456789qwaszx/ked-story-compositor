# 카탈로그 툴 (Vn.CatalogTool)

연출 추출기(ked-staging-extractor) P4 — 다른 게임 영상에서 배운 **카탈로그 초안**(`draft.json` + 조각 그림)을 사람이
고치는 창. 고치기 연산은 `Vn.Authoring/Catalog/CatalogDraft`(Avalonia를 모른다, 테스트 `tests/Vn.Authoring.Tests/Catalog`)에
있고, 이 프로젝트는 그리기와 입력만 한다. 연산의 뜻은 추출기 `catalogdraft.DraftEditor`(명령줄 `py -m ked_staging draft`)와 같다.

```powershell
# 1) 추출기: 영상 → 초안 (대사창 자리는 그 게임의 게임텍스트추출기 프로필)
py -m ked_staging scan 영상.mp4 --box-profile 게임.gte-profile.json --out private\게임\draft
# 2) 이 툴로 고친다
dotnet run --project src\Vn.CatalogTool -- ..\ked-staging-extractor\private\게임\draft
# 3) 추출기: 초안 → 카탈로그 + 튜닝 겹본 → 추출
py -m ked_staging catalog-build private\게임\draft --out private\게임\catalog
py -m ked_staging extract 영상.mp4 --catalog private\게임\catalog\catalog.json --tuning private\게임\catalog\tuning --box-profile 게임.gte-profile.json --text 영상_텍스트.xlsx
```

| 화면 | 하는 일 |
|---|---|
| 왼쪽 | (인물 / 변형 / 표정) 무리와 조각 수. "뺀 조각만 보기"로 뺀 것을 본다 |
| 가운데 | 고른 무리의 조각 썸네일(Ctrl · Shift로 여럿). ★ = 대표(카탈로그 그림의 얼굴), "끝" = 화면 끝에 잘림 |
| 오른쪽 | 인물 이름 바꾸기 · 다른 인물로 합치기(같은 인물 / 변형 b …) · 고른 조각 옮기기(인물 · 변형 · 표정, 표정을 비우면 새 번호) · 빼기 · 되살리기 · 대표로 · 고른 조각이 나온 줄의 화면 |
| 배경 탭 | 판 이름 바꾸기 · 빼기 |

단축키: Ctrl+O 열기 · Ctrl+S 저장 · Ctrl+Z 되돌리기 · Delete 고른 조각 빼기. 저장하지 않고 닫으면 한 번 알리고, 다시
닫으면 버린다. 이름은 영문 소문자로 시작하고 영문 소문자 · 숫자 · `_`만 쓴다(런타임 초상 키 규약).

⚠ 다른 게임의 초안 · 카탈로그는 기밀이다 — 저장소 밖이나 추출기의 `private/`(무시 목록)에 둔다.
