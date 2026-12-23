namespace DataTrace.Application.Realtime;

/// <summary>PLC 通信质量评估结果：0–100 分、等级与可读摘要。</summary>
public sealed record PlcQualityAssessment(
    double Score,
    string Grade,
    double SuccessRate,
    double TimeoutRate,
    string Summary);

/// <summary>
/// PLC 通信质量评分：把成功率、超时率、断线次数与重连次数收敛成一个可比较的 0–100 分。
/// </summary>
/// <remarks>
/// 权重：成功率 50、超时率 25（5% 及以上记 0）、断线 15（逐次衰减）、重连 10（逐次衰减）。
/// 没有样本时按满分展示但标记“无样本”，避免新连接因为 0 条请求被误判为质量差。
/// </remarks>
public static class PlcCommunicationQuality
{
    public static PlcQualityAssessment Assess(
        int totalCount,
        int failureCount,
        int timeoutCount,
        int disconnectCount,
        int reconnectCount)
    {
        var total = Math.Max(0, totalCount);
        var failures = Math.Clamp(failureCount, 0, total == 0 ? 0 : total);
        var timeouts = Math.Clamp(timeoutCount, 0, total == 0 ? 0 : total);
        var disconnects = Math.Max(0, disconnectCount);
        var reconnects = Math.Max(0, reconnectCount);

        if (total == 0)
        {
            return new PlcQualityAssessment(100, "无样本", 1, 0, "尚未产生通信样本");
        }

        var successRate = Math.Clamp(1 - (double)failures / total, 0, 1);
        var timeoutRate = Math.Clamp((double)timeouts / total, 0, 1);

        var successScore = 50 * successRate;
        var timeoutScore = 25 * Math.Max(0, 1 - timeoutRate / 0.05);
        var disconnectScore = 15 / (1 + disconnects);
        var reconnectScore = 10 / (1 + 0.5 * reconnects);
        var score = Math.Round(Math.Clamp(successScore + timeoutScore + disconnectScore + reconnectScore, 0, 100), 1);
        var grade = score >= 90 ? "优" : score >= 75 ? "良" : score >= 60 ? "中" : "差";
        var summary = $"成功率 {successRate * 100:0.0}%，超时率 {timeoutRate * 100:0.00}%，断线 {disconnects} 次，重连 {reconnects} 次";
        return new PlcQualityAssessment(score, grade, successRate, timeoutRate, summary);
    }
}
