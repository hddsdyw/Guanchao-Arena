using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using static Guanchao.Arena.ArenaStyle;

namespace Guanchao.Arena;

internal sealed class KeysWindow : Window
{
    private readonly KeyRing keys;
    internal CheckBox RememberLocation { get; } = new()
    {
        Content = "记住清单位置，下次启动时自动读取原文件",
        IsChecked = true, Margin = new Thickness(0, 11, 0, 8)
    };
    private readonly TextBlock status = Label("", 14, Teal, true);
    private readonly TextBlock result = Label("", 13, Muted);
    private readonly Button forget;
    public KeysWindow(KeyRing ring)
    {
        keys = ring;
        Title = "本机密钥清单";
        Width = 620; Height = 558; MinWidth = 490; MinHeight = 410;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White; FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = 14;
        var panel = new StackPanel { Margin = new Thickness(26, 19, 26, 22) };
        panel.Children.Add(Label("本机密钥清单", 22, Ink, true));
        status.Margin = new Thickness(0, 8, 0, 12);
        panel.Children.Add(status);
        panel.Children.Add(Label("仅 API 选手需要。整份清单一次载入，不会向选手卡写入 Key。使用个人订阅的选手沿用本机登录。", 14));
        panel.Children.Add(RememberLocation);
        panel.Children.Add(Label("只对接下来选择的文件生效。临时使用请先取消勾选。请将清单放在项目外。粘贴仅本次有效，成功后会清除已记住的位置。", 13, Muted));
        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 4) };
        actions.Children.Add(ArenaStyle.Button("选择文件", SelectFile, true));
        actions.Children.Add(ArenaStyle.Button("粘贴整段 JSON", (_, _) => Try(() => keys.Paste(Clipboard.GetText()), "清单已载入。剪贴板仍由你管理。")));
        forget = ArenaStyle.Button("忘记清单", (_, _) => Try(keys.Forget, "已忘记清单，原文件未删除。"));
        forget.Foreground = Red;
        actions.Children.Add(forget);
        panel.Children.Add(actions);
        result.Margin = new Thickness(0, 4, 0, 12);
        panel.Children.Add(result);
        panel.Children.Add(Label("格式示例", 13, Muted, true));
        panel.Children.Add(new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"),
            FontSize = 13, Background = ArenaStyle.Canvas, BorderThickness = new Thickness(0), Padding = new Thickness(10),
            Margin = new Thickness(0, 6, 0, 8),
            Text = """
            {
              "format": "arena.keys.v1",
              "keys": [
                { "endpoint": "https://api.deepseek.com/chat/completions",
                  "key": "替换为你自己的密钥" }
              ]
            }
            """
        });
        panel.Children.Add(Label("可在 keys 数组中添加多条。完整接口地址必须匹配。同一接口可加 playerId 指定某位选手，优先使用该选手的专属密钥。", 13, Muted));
        var close = ArenaStyle.Button("完成", (_, _) => Close());
        close.IsCancel = true; close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(close);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        status.Text = keys.Status;
        ArenaStyle.Show(forget, keys.Count != 0 || keys.Remembered || keys.FromFile);
    }
    private void SelectFile(object sender, RoutedEventArgs e)
    {
        var chooser = new OpenFileDialog
        {
            Filter = "密钥清单 (*.json)|*.json", AddToRecent = false, Title = "选择个人密钥清单",
            RestoreDirectory = true, ClientGuid = Guid.Parse("dd114c43-bb07-4b87-83cf-34a20ba304a1")
        };
        if (chooser.ShowDialog(this) == true) LoadFile(chooser.FileName);
    }
    internal void LoadFile(string path) =>
        Try(() => keys.SelectFile(path, RememberLocation.IsChecked == true), "已载入清单，未复制原文件。");
    private void Try(Action change, string ok)
    {
        try
        {
            change();
            result.Text = ok;
            result.Foreground = Teal;
        }
        catch (Exception e)
        {
            result.Foreground = Red;
            result.Text = e is InvalidDataException ? e.Message : "无法处理清单，请检查文件权限或剪贴板内容。";
        }
        UpdateStatus();
    }
}
