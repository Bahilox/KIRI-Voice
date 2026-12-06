[Reading 145 lines from start (total: 145 lines, 0 remaining)]

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KiriVoice;

public sealed class UpdateProgressWindow : Window
{
    private readonly TextBlock _stage;
    private readonly TextBlock _percent;
    private readonly TextBlock _details;
    private readonly TextBlock _eta;
    private readonly ProgressBar _bar;
    private readonly StackPanel _steps;
    private readonly string[] _stepNames =
    {
        "Проверка новой версии",
        "Скачивание файлов",
        "Распаковка архива",
        "Замена файлов программы",
        "Перезапуск KIRI Voice"
    };
    private readonly TextBlock[] _stepLabels = new TextBlock[5];
    private int _currentStep = -1;

    public UpdateProgressWindow(string version)
    {
        Title = "Обновление KIRI Voice";
        Width = 480;
        Height = 470;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(23, 25, 31));
        Foreground = Brushes.White;
        FontFamily = new FontFamily("Segoe UI");
        ShowInTaskbar = true;

        var root = new StackPanel { Margin = new Thickness(26) };
        root.Children.Add(new TextBlock
        {
            Text = "Обновление KIRI Voice",
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(161, 166, 179))
        });
        root.Children.Add(new TextBlock
        {
            Text = $"Установка версии {version}",
            FontSize = 25,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 5, 0, 22)
        });

        _stage = new TextBlock { Text = "Подготовка...", FontSize = 15, FontWeight = FontWeights.SemiBold };
        root.Children.Add(_stage);

        var line = new Grid { Margin = new Thickness(0, 14, 0, 7) };
        _bar = new ProgressBar
        {
            Height = 12,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Foreground = new SolidColorBrush(Color.FromRgb(88, 101, 242)),
            Background = new SolidColorBrush(Color.FromRgb(53, 57, 68))
        };
        line.Children.Add(_bar);
        root.Children.Add(line);

        var info = new Grid();
        info.ColumnDefinitions.Add(new ColumnDefinition());
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _details = new TextBlock { Text = "Ожидание", Foreground = new SolidColorBrush(Color.FromRgb(161, 166, 179)), FontSize = 12 };
        _percent = new TextBlock { Text = "0%", FontWeight = FontWeights.SemiBold, FontSize = 12 };
        Grid.SetColumn(_percent, 1);
        info.Children.Add(_details);
        info.Children.Add(_percent);
        root.Children.Add(info);

        _eta = new TextBlock
        {
            Text = "Оценка времени появится после начала операции",
            Foreground = new SolidColorBrush(Color.FromRgb(161, 166, 179)),
            FontSize = 12,
            Margin = new Thickness(0, 5, 0, 20)
        };
        root.Children.Add(_eta);

        root.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromRgb(53, 57, 68)),
            Margin = new Thickness(0, 0, 0, 16)
        });

        _steps = new StackPanel();
        for (var i = 0; i < _stepNames.Length; i++)
        {
            var label = new TextBlock
            {
                Text = "○  " + _stepNames[i],
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromRgb(130, 136, 150)),
                Margin = new Thickness(0, 6, 0, 6)
            };
            _stepLabels[i] = label;
            _steps.Children.Add(label);
        }
        root.Children.Add(_steps);
        Content = root;
    }

    public void SetStage(int step, string title, string details, double? progress = null, string eta = "")
    {
        Dispatcher.Invoke(() =>
        {
            if (step >= 0 && step < _stepLabels.Length)
            {
                _currentStep = step;
                for (var i = 0; i < _stepLabels.Length; i++)
                {
                    var prefix = i < step ? "✓  " : i == step ? "●  " : "○  ";
                    _stepLabels[i].Text = prefix + _stepNames[i];
                    _stepLabels[i].Foreground = i < step
                        ? Brushes.LightGreen
                        : i == step ? Brushes.White : new SolidColorBrush(Color.FromRgb(130, 136, 150));
                }
            }

            _stage.Text = title;
            _details.Text = details;
            _eta.Text = eta;
            if (progress.HasValue)
            {
                _bar.IsIndeterminate = false;
                _bar.Value = Math.Clamp(progress.Value, 0, 100);
                _percent.Text = $"{_bar.Value:0}%";
            }
            else
            {
                _bar.IsIndeterminate = true;
                _percent.Text = "…";
            }
        });
    }
}