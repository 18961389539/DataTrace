namespace DataTrace.Globalization;

/// <summary>
/// 辅助功能标签（aria-label / 读屏文本）与 MudBlazor 控件本地化的统一出处。
/// </summary>
public static class AccessibilityLabels
{
    public const string SkipToMainContent = "跳至主要内容";
    public const string MainNavigation = "主导航";
    public const string SideNavigation = "侧边导航";
    public const string ToggleMenu = "展开或收起菜单";
    public const string ToggleMenuTooltip = "展开/收起菜单";
    public const string QuickLookup = "扫码或流水号快速查找";
    public const string QuickLookupTooltip = "扫码或输入流水号 / 托盘码快速查找";
    public const string ShopFloorMode = "大屏模式";
    public const string ShopFloorTooltip = "大屏模式：隐藏菜单与顶栏、放大看板字号，适合车间常亮屏";
    public const string ExitShopFloor = "退出大屏";
    public const string ChangePassword = "修改密码";
    public const string Logout = "退出";
    public const string ShowPassword = "显示密码";
    public const string HidePassword = "隐藏密码";
    public const string Close = "关闭";
    public const string Refreshing = "正在刷新";
    public const string PageHelp = "本页说明";
    public const string InstallApp = "安装 DataTrace 应用";
    public const string InstallAppTooltip = "安装 DataTrace 桌面应用";
    public const string ThemeToLight = "切换到浅色主题";
    public const string ThemeToDark = "切换到深色主题";
    public const string CloseTrialResults = "关闭试读结果";
    public const string LineAlarm = "整线异常";
    public const string ChartDataTable = "图表采样点数值表";

    public static string RemoveFilter(string label) => $"移除筛选条件：{label}";
    public static string Hint(string title) => $"说明：{title}";

    /// <summary>MudBlazor 通用控件的可访问名称与日历导航文本。</summary>
    public static IReadOnlyDictionary<string, string> MudTranslations { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Open Date Picker"] = "打开日期选择器",
            ["Close Picker"] = "关闭日期选择器",
            ["MudBaseDatePicker_NextMonth"] = "下个月：{0}",
            ["MudBaseDatePicker_NextYear"] = "下一年：{0}年",
            ["MudBaseDatePicker_PrevMonth"] = "上个月：{0}",
            ["MudBaseDatePicker_PrevYear"] = "上一年：{0}年",
            ["MudInput_Clear"] = "清除",
            ["MudInput_Decrement"] = "减少数值",
            ["MudInput_Increment"] = "增加数值",
            ["MudPagination_CurrentPage"] = "当前第 {0} 页",
            ["MudPagination_FirstPage"] = "第一页",
            ["MudPagination_LastPage"] = "最后一页",
            ["MudPagination_NextPage"] = "下一页",
            ["MudPagination_PageIndex"] = "第 {0} 页",
            ["MudPagination_PreviousPage"] = "上一页",
            ["MudTablePager_FirstPage"] = "第一页",
            ["MudTablePager_LastPage"] = "最后一页",
            ["MudTablePager_NextPage"] = "下一页",
            ["MudTablePager_PreviousPage"] = "上一页",
            // 兜底英文短语：第三方组件或后续升级新增资源键时，不把英文辅助标签直接暴露给读屏。
            ["Open date picker"] = "打开日期选择器",
            ["Close picker"] = "关闭日期选择器",
            ["Previous page"] = "上一页",
            ["Next page"] = "下一页",
            ["First page"] = "第一页",
            ["Last page"] = "最后一页",
            ["Increment"] = "增加数值",
            ["Decrement"] = "减少数值",
            ["Clear"] = "清除",
            ["Close"] = "关闭",
            ["Cancel"] = "取消",
            ["Toggle"] = "切换",
            ["Search"] = "搜索",
            ["No data"] = "暂无数据",
            ["Loading..."] = "正在加载…"
        };
}

/// <summary>常用操作按钮与状态的短文案，供页面与对话框复用。</summary>
public static class CommonTexts
{
    public const string Cancel = "取消";
    public const string Confirm = "确认";
    public const string Close = "关闭";
    public const string Retry = "重试";
    public const string Save = "保存";
    public const string Saving = "保存中…";
    public const string Exporting = "导出中…";
    public const string Loading = "读取中…";
    public const string Processing = "处理中…";
    public const string JustNow = "刚刚";
}
