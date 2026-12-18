namespace DataTrace.Globalization;

/// <summary>图表公共组件的状态与交互文案，供所有折线图/迷你图统一使用。</summary>
public static class ChartTexts
{
    public const string Loading = "加载中…";
    public const string Stale = "数据已过期";
    public const string StaleHint = "当前显示的是最后一次成功采集的数据。";
    public const string Abnormal = "数据异常";
    public const string InvalidPoint = "数据异常（非有限数值）";
    public const string PartialInvalid = "部分数据点异常，已跳过绘制。";
    public const string AllInvalid = "全部数据点异常，无法绘制曲线。";

    public static string InvalidPoints(int count)
        => count == 1 ? "有 1 个数据点异常，已跳过绘制。" : $"有 {count} 个数据点异常，已跳过绘制。";

    public const string PinnedHint = "已固定：按 Esc 取消";
    public const string KeyMoveHint = "方向键移动，Esc 取消";
    public const string DragReadoutHint = "拖动查看，松手固定";
    public const string ExpandDataTable = "展开数值表";
    public const string CollapseDataTable = "收起数值表";
    public const string DataTableCaption = "图表实际绘制的采样点。密集数据按极值保留策略抽稀，原始数据请使用对应的数据导出功能。";
    public const string TableStaleNote = "当前数据已过期，显示的是最后一次成功采集值。";
    public const string TableAbnormalNote = "表格中包含异常数据点，已标注。";
}
