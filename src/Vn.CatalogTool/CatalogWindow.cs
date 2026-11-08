using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Vn.Authoring.Catalog;

namespace Vn.CatalogTool;

/// <summary>
/// 카탈로그 초안 창. 왼쪽: (인물 / 변형 / 표정) 무리 · 가운데: 고른 무리의 조각 썸네일(여럿 고르기) ·
/// 오른쪽: 고치기(이름 바꾸기 · 합치기 · 옮기기 · 빼기 · 대표) · 고른 조각이 나온 줄의 화면. 배경은 다른 탭.
/// 단축키: Ctrl+O 열기 · Ctrl+S 저장 · Ctrl+Z 되돌리기 · Delete 고른 조각 빼기.
/// </summary>
public sealed class CatalogWindow : Window
{
    private const int ThumbHeight = 160;

    private CatalogDraft? _draft;
    private bool _dirty;
    private bool _closeAnyway;
    private string? _focus;          // 다시 그릴 때 고를 인물(이름을 바꾸거나 합친 뒤)

    private readonly ListBox _groups = new() { MinWidth = 220 };
    private readonly ListBox _pieces = new() { SelectionMode = SelectionMode.Multiple };
    private readonly ListBox _backgrounds = new();
    private readonly CheckBox _showExcluded = new() { Content = "뺀 조각만 보기" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4) };
    private readonly TextBlock _pieceInfo = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Image _frame = new() { Stretch = Stretch.Uniform, MaxHeight = 220 };
    private readonly TextBox _renameBox = new() { PlaceholderText = "새 이름 (영문 소문자)" };
    private readonly ComboBox _mergeTarget = new() { MinWidth = 140, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _mergeVariant = new() { PlaceholderText = "변형으로 (예: b) — 비우면 같은 인물", };
    private readonly TextBox _moveCharacter = new() { PlaceholderText = "인물" };
    private readonly TextBox _moveVariant = new() { PlaceholderText = "변형 (a)" };
    private readonly TextBox _moveEmotion = new() { PlaceholderText = "표정 번호 (비우면 새 번호)" };
    private readonly TextBox _bgRename = new() { PlaceholderText = "새 배경 이름" };
    private readonly Dictionary<string, Bitmap?> _thumbs = new(StringComparer.Ordinal);

    public CatalogWindow(string? startPath)
    {
        Title = "카탈로그 툴";
        Width = 1400;
        Height = 860;

        _groups.ItemTemplate = new FuncDataTemplate<DraftGroup>((g, _) => new TextBlock { Text = g?.Label ?? "" });
        _groups.SelectionChanged += (_, _) => ShowPieces();
        _showExcluded.IsCheckedChanged += (_, _) => ShowPieces();

        _pieces.ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel { Orientation = Orientation.Horizontal });
        _pieces.ItemTemplate = new FuncDataTemplate<DraftObservation>((o, _) => PieceTile(o));
        _pieces.SelectionChanged += (_, _) => ShowSelection();

        _backgrounds.ItemTemplate = new FuncDataTemplate<DraftBackground>((b, _) => BackgroundTile(b));

        var tabs = new TabControl
        {
            ItemsSource = new[]
            {
                new TabItem { Header = "인물", Content = CharacterPage() },
                new TabItem { Header = "배경", Content = BackgroundPage() },
            },
        };

        var root = new DockPanel();
        var toolbar = Toolbar();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(toolbar);
        root.Children.Add(_status);
        root.Children.Add(tabs);
        Content = root;

        KeyDown += OnKeyDown;
        Closing += OnClosing;
        Opened += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(startPath))
            {
                Open(startPath);
            }
            else
            {
                Say("초안 폴더를 여세요(Ctrl+O) — 추출기 `py -m ked_staging scan 영상 --out 폴더`가 만든 것.");
            }
        };
    }

    // ── 화면 짜기 ──

    private Control Toolbar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8) };
        bar.Children.Add(Button("초안 열기… (Ctrl+O)", async () => await PickAndOpen()));
        bar.Children.Add(Button("저장 (Ctrl+S)", Save));
        bar.Children.Add(Button("되돌리기 (Ctrl+Z)", Undo));
        bar.Children.Add(new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0),
            Text = "다 고쳤으면: py -m ked_staging catalog-build <초안 폴더> --out <카탈로그 폴더>",
            Opacity = 0.7,
        });
        return bar;
    }

    private Control CharacterPage()
    {
        var left = new DockPanel { Margin = new Thickness(8) };
        var leftHead = new TextBlock { Text = "인물 / 변형 / 표정 (조각 수)", FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(leftHead, Dock.Top);
        DockPanel.SetDock(_showExcluded, Dock.Bottom);
        left.Children.Add(leftHead);
        left.Children.Add(_showExcluded);
        left.Children.Add(_groups);

        var center = new ScrollViewer { Content = _pieces, Margin = new Thickness(4, 8) };

        var right = new StackPanel { Spacing = 6, Margin = new Thickness(8), Width = 330 };
        right.Children.Add(Header("고른 인물"));
        right.Children.Add(_renameBox);
        right.Children.Add(Button("이름 바꾸기", () => Act(d =>
        {
            d.RenameCharacter(SelectedGroup().Character, _renameBox.Text ?? "");
            _focus = CatalogDraft.CheckName(_renameBox.Text ?? "");
        })));
        right.Children.Add(new TextBlock { Text = "다른 인물로 합치기", Margin = new Thickness(0, 6, 0, 0) });
        right.Children.Add(_mergeTarget);
        right.Children.Add(_mergeVariant);
        right.Children.Add(Button("합치기", () => Act(d =>
        {
            string target = _mergeTarget.SelectedItem as string ?? throw new CatalogDraftException("합칠 인물을 고르세요");
            d.MergeCharacters(SelectedGroup().Character, target, _mergeVariant.Text);
            _focus = target;
        })));

        right.Children.Add(Header("고른 조각"));
        var moveRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,60,*"), ColumnSpacing = 4 };
        Grid.SetColumn(_moveVariant, 1);
        Grid.SetColumn(_moveEmotion, 2);
        moveRow.Children.Add(_moveCharacter);
        moveRow.Children.Add(_moveVariant);
        moveRow.Children.Add(_moveEmotion);
        right.Children.Add(moveRow);
        right.Children.Add(Button("옮기기 (인물 · 변형 · 표정)", () => Act(d =>
        {
            string e = d.Move(SelectedIds(), _moveCharacter.Text ?? "", _moveVariant.Text ?? "a",
                string.IsNullOrWhiteSpace(_moveEmotion.Text) ? null : _moveEmotion.Text);
            Say($"옮김 → 표정 {e}");
        })));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(Button("빼기 (Delete)", () => Act(d => d.Exclude(SelectedIds(), true))));
        row.Children.Add(Button("되살리기", () => Act(d => d.Exclude(SelectedIds(), false))));
        row.Children.Add(Button("대표로", () => Act(d =>
        {
            var ids = SelectedIds();
            if (ids.Count != 1)
            {
                throw new CatalogDraftException("대표는 조각 하나를 골라야 한다");
            }

            d.SetRepresentative(ids[0]);
        })));
        right.Children.Add(row);
        right.Children.Add(_pieceInfo);
        right.Children.Add(_frame);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(center, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(center);
        grid.Children.Add(new ScrollViewer { Content = right, [Grid.ColumnProperty] = 2 });
        return grid;
    }

    private Control BackgroundPage()
    {
        var right = new StackPanel { Spacing = 6, Margin = new Thickness(8), Width = 300 };
        right.Children.Add(Header("고른 배경"));
        right.Children.Add(_bgRename);
        right.Children.Add(Button("이름 바꾸기", () => Act(d => d.RenameBackground(SelectedBackground().Key, _bgRename.Text ?? ""))));
        right.Children.Add(Button("빼기 / 되살리기", () => Act(d =>
        {
            DraftBackground b = SelectedBackground();
            d.ExcludeBackground(b.Key, !b.Excluded);
        })));
        right.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
            Text = "판은 같은 배경 줄들의 화소 중앙값이다. 장면 내내 한자리에 선 인물은 판에 남을 수 있다 — 그런 판은 빼고 원본 배경을 쓰세요.",
        });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var list = new ScrollViewer { Content = _backgrounds, Margin = new Thickness(8) };
        grid.Children.Add(list);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private Control PieceTile(DraftObservation? o)
    {
        if (o is null)
        {
            return new TextBlock();
        }

        var panel = new StackPanel { Width = 140, Margin = new Thickness(2) };
        panel.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x3a, 0x3a, 0x44)),
            Height = ThumbHeight,
            Child = new Image { Source = Thumb(o.Png), Stretch = Stretch.Uniform },
        });
        panel.Children.Add(new TextBlock
        {
            FontSize = 11,
            Text = $"{(o.IsRepresentative ? "★ " : "")}{o.Id} · 줄 {o.Line}{(o.Edge ? " · 끝" : "")}",
        });
        return panel;
    }

    private Control BackgroundTile(DraftBackground? b)
    {
        if (b is null)
        {
            return new TextBlock();
        }

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(2) };
        panel.Children.Add(new Image { Source = Thumb(b.Plate, 120), Height = 120, Stretch = Stretch.Uniform });
        panel.Children.Add(new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Text = $"{b.Key}{(b.Excluded ? " (뺌)" : "")} · 줄 {b.LineCount}",
        });
        return panel;
    }

    private static TextBlock Header(string text)
        => new() { Text = text, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 8, 0, 0) };

    private static Button Button(string text, Action onClick)
    {
        var b = new Button { Content = text };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Button Button(string text, Func<Task> onClick)
    {
        var b = new Button { Content = text };
        b.Click += async (_, _) => await onClick();
        return b;
    }

    // ── 열기 · 저장 ──

    private async Task PickAndOpen()
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "카탈로그 초안 폴더(draft.json이 든 곳)", AllowMultiple = false });
        string? path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path is not null)
        {
            Open(path);
        }
    }

    private void Open(string path)
    {
        try
        {
            _draft = CatalogDraft.Load(path);
            _thumbs.Clear();
            _dirty = false;
            Refresh();
            Say($"열었다: {_draft.Path}");
        }
        catch (Exception e) when (e is IOException or CatalogDraftException or System.Text.Json.JsonException
                                      or UnauthorizedAccessException)
        {
            Say($"열지 못했다: {e.Message}", error: true);
        }
    }

    private void Save()
    {
        if (_draft is null)
        {
            return;
        }

        try
        {
            _draft.Save();
            _dirty = false;
            Refresh();
            Say($"저장했다: {_draft.Path}");
        }
        catch (IOException e)
        {
            Say($"저장하지 못했다: {e.Message}", error: true);
        }
    }

    private void Undo()
    {
        if (_draft?.Undo() == true)
        {
            _dirty = true;
            Refresh();
            Say("되돌렸다");
        }
    }

    // ── 고치기 ──

    private void Act(Action<CatalogDraft> edit)
    {
        if (_draft is null)
        {
            Say("먼저 초안을 여세요", error: true);
            return;
        }

        try
        {
            edit(_draft);
            _dirty = true;
            Refresh();
        }
        catch (CatalogDraftException e)
        {
            Say(e.Message, error: true);
        }
    }

    private DraftGroup SelectedGroup()
        => _groups.SelectedItem as DraftGroup ?? throw new CatalogDraftException("왼쪽에서 무리를 고르세요");

    private DraftBackground SelectedBackground()
        => _backgrounds.SelectedItem as DraftBackground ?? throw new CatalogDraftException("배경을 고르세요");

    private List<string> SelectedIds()
    {
        var ids = (_pieces.SelectedItems ?? Array.Empty<object>()).OfType<DraftObservation>().Select(o => o.Id).ToList();
        if (ids.Count == 0)
        {
            throw new CatalogDraftException("가운데에서 조각을 고르세요(Ctrl · Shift로 여럿)");
        }

        return ids;
    }

    // ── 다시 그리기 ──

    private void Refresh()
    {
        if (_draft is null)
        {
            return;
        }

        var keep = _groups.SelectedItem as DraftGroup;
        var groups = _draft.Groups();
        _groups.ItemsSource = groups;
        _groups.SelectedItem =
            (_focus is not null ? groups.FirstOrDefault(g => g.Character == _focus) : null)
            ?? (keep is not null ? groups.FirstOrDefault(g => (g.Character, g.Variant, g.Emotion) == (keep.Character, keep.Variant, keep.Emotion)) : null)
            ?? (keep is not null ? groups.FirstOrDefault(g => g.Character == keep.Character) : null)
            ?? groups.FirstOrDefault();
        _focus = null;
        _mergeTarget.ItemsSource = _draft.Characters();
        _backgrounds.ItemsSource = _draft.Backgrounds;
        ShowPieces();
        Title = $"카탈로그 툴 — {_draft.Folder}{(_dirty ? " *" : "")}";
        int people = _draft.Characters().Count;
        Say($"인물 {people} · 무리 {groups.Count} · 조각 {_draft.Live.Count}(뺀 것 {_draft.Excluded.Count}) · 배경 {_draft.Backgrounds.Count}"
            + (_dirty ? " · 저장 안 함" : ""));
    }

    private void ShowPieces()
    {
        if (_draft is null)
        {
            return;
        }

        if (_showExcluded.IsChecked == true)
        {
            _pieces.ItemsSource = _draft.Excluded;
            return;
        }

        _pieces.ItemsSource = _groups.SelectedItem is DraftGroup g
            ? _draft.Live.Where(o => o.Character == g.Character && o.Variant == g.Variant && o.Emotion == g.Emotion).ToList()
            : Array.Empty<DraftObservation>();
        if (_groups.SelectedItem is DraftGroup sel)
        {
            _renameBox.Text = sel.Character;
            _moveCharacter.Text = sel.Character;
            _moveVariant.Text = sel.Variant;
        }
    }

    private void ShowSelection()
    {
        var picked = (_pieces.SelectedItems ?? Array.Empty<object>()).OfType<DraftObservation>().ToList();
        if (_draft is null || picked.Count != 1)
        {
            _pieceInfo.Text = picked.Count > 1 ? $"조각 {picked.Count}개 고름" : "";
            _frame.Source = null;
            return;
        }

        DraftObservation o = picked[0];
        var box = o.Bbox;
        _pieceInfo.Text = $"{o.Id} · {o.Character}/{o.Variant}/{o.Emotion} · 줄 {o.Line} ({o.Time:0.00}초) · 배경 {o.Background}"
                          + (box.Count == 4 ? $" · 자리 {box[0]},{box[1]} {box[2]}×{box[3]}" : "")
                          + (o.Edge ? " · 화면 끝에 잘림" : "");
        string? frame = _draft.FrameOf(o.Line);
        _frame.Source = frame is null ? null : Thumb(frame, 220);
    }

    private Bitmap? Thumb(string relative, int height = ThumbHeight)
    {
        if (_draft is null)
        {
            return null;
        }

        string key = $"{height}:{relative}";
        if (_thumbs.TryGetValue(key, out Bitmap? cached))
        {
            return cached;
        }

        Bitmap? bitmap = null;
        try
        {
            using FileStream stream = File.OpenRead(_draft.AbsolutePath(relative));
            bitmap = Bitmap.DecodeToHeight(stream, height);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            bitmap = null;
        }

        _thumbs[key] = bitmap;
        return bitmap;
    }

    private void Say(string message, bool error = false)
    {
        _status.Text = message;
        _status.Foreground = error ? Brushes.OrangeRed : null;
    }

    // ── 입력 ──

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.S)
        {
            Save();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Z)
        {
            Undo();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.O)
        {
            _ = PickAndOpen();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && _pieces.IsKeyboardFocusWithin)
        {
            Act(d => d.Exclude(SelectedIds(), true));
            e.Handled = true;
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_dirty && !_closeAnyway)
        {
            e.Cancel = true;
            _closeAnyway = true;
            Say("저장하지 않은 고침이 있다 — Ctrl+S로 저장하거나, 한 번 더 닫으면 버린다.", error: true);
        }
    }
}
