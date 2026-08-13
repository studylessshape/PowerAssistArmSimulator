using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PowerAssistArmSimulator.ViewModels;

namespace PowerAssistArmSimulator;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private bool _followLog = true;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
    }

    /// <summary>日志更新时：跟随模式自动滚动到最新。</summary>
    private void LogTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox tb)
            return;
        if (_followLog)
            tb.ScrollToEnd();
    }

    /// <summary>点击日志框：点击末尾（空行）恢复自动滚动，点击其他位置停止滚动。</summary>
    private void LogTextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox tb)
            return;

        var idx = tb.GetCharacterIndexFromPoint(e.GetPosition(tb), true);
        var lastLineStart = tb.Text.LastIndexOf('\n') + 1;
        _followLog = idx >= lastLineStart;
    }
}
