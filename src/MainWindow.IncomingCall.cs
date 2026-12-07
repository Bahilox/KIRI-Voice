using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KiriVoice;

public partial class MainWindow
{
    private bool ShowIncomingCall(string callerId, string callerName)
    {
        var dialog = new Window
        {
            Title = "Входящий звонок — KIRI Voice",
            Width = 350, Height = 330,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true, Background = Brushes.Transparent,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, ShowInTaskbar = false, Topmost = true,
            FontFamily = new FontFamily("Segoe UI")
        };
        Brush ColorBrush(string value) => (Brush)new BrushConverter().ConvertFromString(value)!;
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        var surface = new Border
        {
            Background = ColorBrush("#21192B"), BorderBrush = ColorBrush("#704080"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(22),
            Padding = new Thickness(22), Child = panel
        };
        dialog.Content = surface;
        panel.Children.Add(new TextBlock { Text = "KIRI VOICE  ·  ВХОДЯЩИЙ ЗВОНОК", Foreground = ColorBrush("#D58AE4"),
            FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        UIElement avatar = new TextBlock { Text = string.IsNullOrWhiteSpace(callerName) ? "?" : callerName[..1].ToUpperInvariant(),
            Foreground = Brushes.White, FontSize = 35, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        try
        {
            var bytes = _participantAvatarBytes.TryGetValue(callerId, out var cached) ? cached :
                _friends.FirstOrDefault(f => f.Id == callerId)?.AvatarBytes;
            if (bytes is { Length: > 0 })
                avatar = new Image { Source = CreateAvatarImage(bytes), Width = 76, Height = 76,
                    Stretch = Stretch.UniformToFill, Clip = new EllipseGeometry(new Point(38,38),38,38) };
        }
        catch { }
        panel.Children.Add(new Border { Width = 76, Height = 76, CornerRadius = new CornerRadius(38),
            Background = ColorBrush("#704080"), Child = avatar, Margin = new Thickness(0,20,0,12) });
        panel.Children.Add(new TextBlock { Text = callerName, FontSize = 22, FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(new TextBlock { Text = "Звонит вам", Foreground = ColorBrush("#BBA9C3"),
            FontSize = 13, TextAlignment = TextAlignment.Center, Margin = new Thickness(0,5,0,20) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        void AddAction(string glyph, string label, string color, bool accept)
        {
            var item = new StackPanel { Width = 125 };
            var button = new Button { Content = glyph, Width = 56, Height = 56, FontSize = 25,
                FontFamily = new FontFamily("Segoe UI Symbol"), Foreground = Brushes.White, Background = ColorBrush(color),
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand, ToolTip = label };
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty,new CornerRadius(28));
            border.SetValue(Border.BackgroundProperty,new TemplateBindingExtension(Button.BackgroundProperty));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
            border.AppendChild(presenter); template.VisualTree = border; button.Template = template;
            button.Click += (_,_) => dialog.DialogResult = accept;
            item.Children.Add(button);
            item.Children.Add(new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 12,
                TextAlignment = TextAlignment.Center, Margin = new Thickness(0,7,0,0) });
            buttons.Children.Add(item);
        }
        AddAction("×", "Отклонить", "#C94E65", false);
        AddAction("☎", "Принять", "#329665", true);
        panel.Children.Add(buttons);
        dialog.PreviewKeyDown += (_,args) => { if(args.Key == Key.Escape) { args.Handled = true; dialog.DialogResult = false; } };
        return dialog.ShowDialog() == true;
    }
}