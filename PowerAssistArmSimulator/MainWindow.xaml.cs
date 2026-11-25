using System.Windows;
using System.Windows.Controls;
using PowerAssistArmSimulator.ViewModels;

namespace PowerAssistArmSimulator;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _followLog = true;

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = new MainViewModel();
        _viewModel.LogFlushed += OnLogFlushed;
        DataContext = _viewModel;
    }

    /// <summary>批量刷新后，跟随模式下滚动到最新一行（每次刷新只滚一次）。</summary>
    private void OnLogFlushed()
    {
        if (!_followLog)
            return;

        var count = LogListBox.Items.Count;
        if (count > 0)
            LogListBox.ScrollIntoView(LogListBox.Items[count - 1]);
    }

    /// <summary>用户滚动决定是否继续“跟随最新”：滚到末尾恢复跟随，向上翻看时暂停。</summary>
    private void LogListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer)
            return;

        // 内容变化（追加/裁剪）引起的滚动不代表用户想停止跟随。
        if (e.ExtentHeightChange != 0)
            return;

        _followLog = viewer.VerticalOffset >= viewer.ScrollableHeight - 1;
        _viewModel.IsLogFollowEnabled = _followLog;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.LogFlushed -= OnLogFlushed;
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
