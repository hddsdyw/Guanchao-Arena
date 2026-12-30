using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace Guanchao.Arena;

internal static class ArenaStyle
{
    internal static readonly Brush Ink = ColorBrush(0x172F43), Muted = ColorBrush(0x526A7D),
        Canvas = ColorBrush(0xF2F6FA), Stroke = ColorBrush(0xD6E2EA),
        Teal = ColorBrush(0x006E68), TealWash = ColorBrush(0xE4F5F0),
        Blue = ColorBrush(0x3057A1), BlueWash = ColorBrush(0xEAF0FF),
        Red = ColorBrush(0xA93D34), RedWash = ColorBrush(0xFFF0ED);

    private static Brush ColorBrush(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    internal static TextBlock Label(string text, double size, Brush? color = null, bool bold = false) => new()
    {
        Text = text, FontSize = size, Foreground = color ?? Ink, TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center
    };

    // Use the same hit area and focus indication for primary and secondary commands.
    private static readonly ControlTemplate Command = MakeTemplate();
    private static ControlTemplate MakeTemplate()
    {
        var outer = new FrameworkElementFactory(typeof(Border));
        outer.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        outer.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        outer.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        outer.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        outer.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var text = new FrameworkElementFactory(typeof(ContentPresenter));
        text.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        outer.AppendChild(text);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = outer };
        foreach (var prop in new[] { UIElement.IsMouseOverProperty, UIElement.IsKeyboardFocusedProperty })
        {
            var hover = new Trigger { Property = prop, Value = true };
            hover.Setters.Add(new Setter(Control.BorderBrushProperty, Blue));
            hover.Setters.Add(new Setter(Control.BackgroundProperty, BlueWash));
            hover.Setters.Add(new Setter(Control.ForegroundProperty, Blue));
            template.Triggers.Add(hover);
        }
        var press = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        press.Setters.Add(new Setter(UIElement.OpacityProperty, 0.68));
        template.Triggers.Add(press);
        return template;
    }

    internal static Button Button(string caption, RoutedEventHandler handler, bool primary = false)
    {
        var button = new Button
        {
            Template = Command, Content = caption, Margin = new Thickness(0, 3, 7, 3),
            Padding = new Thickness(12, 6, 12, 6), MinHeight = 33, FontSize = 13,
            FontWeight = FontWeights.SemiBold, Background = primary ? Teal : Brushes.White,
            Foreground = primary ? Brushes.White : Ink, BorderBrush = primary ? Teal : Stroke,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        button.Click += handler;
        return button;
    }

    internal static void Show(UIElement control, bool visible) =>
        control.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
}

// One chronological stream for the live match, local playback and public projection.
internal sealed class ConversationView : Grid
{
    private readonly StackPanel _list = new() { Margin = new Thickness(18, 9, 18, 22), MaxWidth = 1120 };
    private readonly ScrollViewer _scroll;
    private readonly Button _latest;
    private readonly double _size;
    private MatchItem[] _items = [];
    private bool _follow = true;
    private int _round;
    private TextBlock? _firstDecision;
    private bool _scrollQueued;

    internal ConversationView(double size = 15)
    {
        _size = size;
        _scroll = new ScrollViewer
        {
            Content = _list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, CanContentScroll = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, PanningMode = PanningMode.VerticalOnly
        };
        Children.Add(_scroll);
        _latest = ArenaStyle.Button("回到最新 ↓", (_, _) => Follow(), true);
        _latest.VerticalAlignment = VerticalAlignment.Bottom;
        _latest.HorizontalAlignment = HorizontalAlignment.Center;
        _latest.Margin = new Thickness(0, 0, 0, 12);
        _latest.Visibility = Visibility.Collapsed;
        Children.Add(_latest);
        _scroll.ScrollChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, _scroll)) return;
            var nearEnd = _scroll.ScrollableHeight - e.VerticalOffset <= 8;
            if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0 && e.VerticalChange != 0)
                _follow = nearEnd;
            else if (nearEnd) _follow = true;
            if (_follow && !nearEnd) QueueFollow();
            ArenaStyle.Show(_latest, !_follow && !nearEnd);
        };
    }

    private void Follow()
    {
        _follow = true;
        ArenaStyle.Show(_latest, false);
        QueueFollow();
    }

    private void QueueFollow()
    {
        if (_scrollQueued || !IsLoaded) return;
        _scrollQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _scrollQueued = false;
            if (_follow) _scroll.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    internal void Present(MatchItem[] items, bool navigate = false, string empty = "等待开局…")
    {
        bool append = _items.Length > 0 && items.Length >= _items.Length &&
            items.AsSpan(0, _items.Length).SequenceEqual(_items);
        int start = append ? _items.Length : 0;
        if (!append)
        {
            _list.Children.Clear();
            _round = 0;
            _firstDecision = null;
        }
        if (items.Length == 0)
        {
            var hint = ArenaStyle.Label(empty, _size, ArenaStyle.Muted);
            hint.HorizontalAlignment = HorizontalAlignment.Center;
            hint.Margin = new Thickness(12, 38, 12, 16);
            _list.Children.Add(hint);
        }
        foreach (var item in items.Skip(start))
        {
            if (item.Round > 0 && item.Round != _round)
            {
                _round = item.Round;
                _list.Children.Add(Divider($"第 {_round} 轮"));
            }
            switch (item)
            {
                case MessageItem msg:
                    _list.Children.Add(Bubble(msg.Seat, msg.Speaker, msg.Body));
                    break;
                case DecisionItem decision:
                    if (_firstDecision == null)
                    {
                        _firstDecision = ArenaStyle.Label(DecisionText(decision, "先提交"), _size - 1, ArenaStyle.Muted);
                        _firstDecision.TextAlignment = TextAlignment.Center;
                        _firstDecision.Margin = new Thickness(5, 4, 5, 4);
                        _list.Children.Add(_firstDecision);
                    }
                    else
                    {
                        _firstDecision.Text += "    ·    " + DecisionText(decision, "后提交");
                        _firstDecision = null;
                    }
                    break;
                case ResultItem result:
                    _list.Children.Add(Divider("身份揭晓  ·  本场得分"));
                    _list.Children.Add(Result(result));
                    break;
                case NotesItem notes:
                    _list.Children.Add(Divider("赛后留言"));
                    _list.Children.Add(Bubble(0, "甲", notes.Left, true));
                    _list.Children.Add(Bubble(1, "乙", notes.Right, true));
                    break;
                default:
                    var line = ArenaStyle.Label(item.Text, _size - 1, ArenaStyle.Teal, true);
                    line.TextAlignment = TextAlignment.Center;
                    line.Margin = new Thickness(5, 10, 5, 8);
                    _list.Children.Add(line);
                    break;
            }
        }
        _items = items;
        if (navigate) Follow();
        else if (_follow && start != items.Length) QueueFollow();
    }

    private static string DecisionText(DecisionItem decision, string order) =>
        $"{decision.Speaker} {order}" + (decision.Choice == null ? "" : $"（{decision.Choice}）");

    private FrameworkElement Divider(string title)
    {
        var box = new Grid { Margin = new Thickness(0, 11, 0, 7) };
        box.Children.Add(new Border { Height = 1, Background = ArenaStyle.Stroke, VerticalAlignment = VerticalAlignment.Center });
        var text = ArenaStyle.Label(title, _size - 1, ArenaStyle.Muted, true);
        text.TextAlignment = TextAlignment.Center;
        box.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, CornerRadius = new CornerRadius(14),
            Padding = new Thickness(15, 4, 15, 4), Background = ArenaStyle.Canvas, Child = text
        });
        return box;
    }

    private FrameworkElement Bubble(int seat, string speaker, string body, bool note = false)
    {
        var left = seat == 0;
        var side = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        var lane = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        lane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(left ? 4 : 1, GridUnitType.Star) });
        lane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(left ? 1 : 4, GridUnitType.Star) });
        var row = new DockPanel { HorizontalAlignment = side };
        Grid.SetColumn(row, seat);
        lane.Children.Add(row);
        var mark = ArenaStyle.Label(left ? "甲" : "乙", _size, Brushes.White, true);
        mark.TextAlignment = TextAlignment.Center;
        var avatar = new Border
        {
            Width = _size + 18, Height = _size + 18, CornerRadius = new CornerRadius((_size + 18) / 2),
            Background = left ? ArenaStyle.Teal : ArenaStyle.Blue, Child = mark, VerticalAlignment = VerticalAlignment.Top,
            Margin = left ? new Thickness(0, 1, 9, 0) : new Thickness(9, 1, 0, 0)
        };
        DockPanel.SetDock(avatar, left ? Dock.Left : Dock.Right);
        row.Children.Add(avatar);
        var content = new StackPanel();
        if (speaker != (left ? "甲" : "乙"))
        {
            var name = ArenaStyle.Label(speaker, _size - 2, left ? ArenaStyle.Teal : ArenaStyle.Blue, true);
            name.Margin = new Thickness(0, 0, 0, 3);
            content.Children.Add(name);
        }
        var text = ArenaStyle.Label(body.Length == 0 ? "未留言" : body, _size, body.Length == 0 ? ArenaStyle.Muted : ArenaStyle.Ink);
        text.LineHeight = _size * 1.58;
        content.Children.Add(text);
        row.Children.Add(new Border
        {
            Background = left ? ArenaStyle.TealWash : ArenaStyle.BlueWash, Padding = new Thickness(14, 8, 14, 9),
            CornerRadius = left ? new CornerRadius(3, 13, 13, 13) : new CornerRadius(13, 3, 13, 13),
            Child = content
        });
        AutomationProperties.SetName(lane, (note ? "赛后留言" : $"第 {_round} 轮") + " · " + speaker);
        return lane;
    }

    private FrameworkElement Result(ResultItem result)
    {
        var pair = new UniformGrid { Rows = 1, Columns = 2 };
        void Card(int seat, SeatResult item)
        {
            bool left = seat == 0;
            var tone = left ? ArenaStyle.Teal : ArenaStyle.Blue;
            var box = new StackPanel();
            var header = new DockPanel();
            var score = ArenaStyle.Label($"{item.Points:0.#} 分", _size + 4, tone, true);
            DockPanel.SetDock(score, Dock.Right);
            header.Children.Add(score);
            header.Children.Add(ArenaStyle.Label($"{"甲乙"[seat]}   {item.Name}  ·  {item.Family}", _size + 1, tone, true));
            box.Children.Add(header);
            box.Children.Add(ArenaStyle.Label(item.Model, _size - 2, ArenaStyle.Muted));
            var choice = ArenaStyle.Label(item.Choice, _size, item.Correct switch
            {
                true => ArenaStyle.Teal, false => ArenaStyle.Red, _ => ArenaStyle.Ink
            }, true);
            choice.Margin = new Thickness(0, 8, 0, 0);
            box.Children.Add(choice);
            pair.Children.Add(new Border
            {
                Background = left ? ArenaStyle.TealWash : ArenaStyle.BlueWash,
                CornerRadius = new CornerRadius(10), Padding = new Thickness(15, 10, 15, 12),
                Margin = left ? new Thickness(0, 2, 5, 2) : new Thickness(5, 2, 0, 2), Child = box
            });
        }
        Card(0, result.Left);
        Card(1, result.Right);
        return pair;
    }
}

internal sealed class RoundBar : StackPanel
{
    private readonly RoundCursor _cursor;
    private readonly TextBlock _where = ArenaStyle.Label("", 13, ArenaStyle.Muted, true);
    private readonly Button _prev, _next, _all;

    internal RoundBar(RoundCursor cursor, Action render)
    {
        _cursor = cursor;
        Orientation = Orientation.Horizontal;
        void Move(int delta)
        {
            if (delta == 0) cursor.Toggle();
            else cursor.Step(delta);
            render();
        }
        _where.Margin = new Thickness(6, 0, 12, 0);
        _where.TextAlignment = TextAlignment.Center;
        _prev = ArenaStyle.Button("上一轮", (_, _) => Move(-1));
        _next = ArenaStyle.Button("下一轮", (_, _) => Move(1));
        _all = ArenaStyle.Button("显示全部", (_, _) => Move(0));
        Children.Add(_where);
        Children.Add(_prev);
        Children.Add(_next);
        Children.Add(_all);
        Sync();
    }

    internal void Sync()
    {
        _where.Text = _cursor.Position;
        // Keep the click target stable while stepping through the middle rounds.
        _where.MinWidth = 66;
        _prev.Visibility = _cursor.HasPrevious ? Visibility.Visible : Visibility.Hidden;
        _next.Visibility = _cursor.HasNext ? Visibility.Visible : Visibility.Hidden;
        _all.Content = _cursor.ToggleLabel;
        ArenaStyle.Show(this, _cursor.HasPrevious || _cursor.HasNext);
    }
}
