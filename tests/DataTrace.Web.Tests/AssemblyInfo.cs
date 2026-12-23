using Xunit;

// bUnit 的对话框与 MudBlazor 组件共用静态渲染状态，并行运行 collection 会互相干扰，
// 造成 UnknownEventHandlerIdException 和断言时序抖动。Web 测试总量约 970 条，串行约 70 秒。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
