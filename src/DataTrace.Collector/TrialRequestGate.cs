using System.Collections.Concurrent;

namespace DataTrace.Collector;

/// <summary>
/// 试读请求闸门：同一台 PLC（或同一个文件源工站）同一时刻只允许一个试读请求在途。
/// </summary>
/// <remarks>
/// 工站试读、点位单点试读与连接页读取测试共用同一个单据注册实例；
/// 后到者立即返回「已有试读请求正在执行」而不是排队 —— 重叠的两个试读会互相抢队列配额、
/// 让工程师把「对方占着通信」误判成「我的地址读不到」。
/// </remarks>
public sealed class TrialRequestGate
{
    public const string BusyMessage = "已有试读请求正在执行，请等待本次读取结束后再试。";

    private readonly ConcurrentDictionary<string, byte> _active = new(StringComparer.Ordinal);

    public static string PlcKey(int plcConnectionId) => $"plc:{plcConnectionId}";

    public static string FileKey(int stationId) => $"file:{stationId}";

    /// <summary>
    /// 尝试占用某个试读目标。返回 false 时 <paramref name="reason"/> 说明被谁挡住。
    /// </summary>
    public bool TryEnter(string key, out string? reason)
    {
        if (_active.TryAdd(key, 0))
        {
            reason = null;
            return true;
        }

        reason = BusyMessage;
        return false;
    }

    public void Exit(string key) => _active.TryRemove(key, out _);

    public bool IsBusy(string key) => _active.ContainsKey(key);
}
