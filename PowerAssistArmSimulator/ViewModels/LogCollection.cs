using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace PowerAssistArmSimulator.ViewModels;

/// <summary>
/// 通讯日志集合：支持“一次从头部删除一批”的批量裁剪。
/// WPF 的列表虚拟化使追加成本与总行数无关，而批量裁剪只触发一次 Reset 通知，
/// 避免逐条 RemoveAt(0) 产生成千上万次集合变更通知拖慢界面。
/// </summary>
public sealed class LogCollection : ObservableCollection<string>
{
    /// <summary>从头部批量删除指定数量的日志行（只发一次 Reset 通知）。</summary>
    public void RemoveFromStart(int count)
    {
        if (count <= 0)
            return;

        if (count >= Count)
        {
            Clear();
            return;
        }

        // 默认构造函数下 ObservableCollection<T> 内部就是 List<T>，批量删除后只通知一次 Reset。
        // 若内部集合不是 List<T>（例如将来改用自定义集合），退化为逐条删除，保证行为仍然正确。
        if (Items is List<string> list)
        {
            list.RemoveRange(0, count);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return;
        }

        for (var i = 0; i < count; i++)
            RemoveAt(0);
    }
}
