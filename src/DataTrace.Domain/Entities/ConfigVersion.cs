using System.ComponentModel.DataAnnotations;

namespace DataTrace.Domain.Entities;

public class ConfigVersion
{
    public int Id { get; set; }

    /// <summary>
    /// 配置版本号；作为乐观并发令牌，两个会话同时基于同一版本保存时后提交者会失败而不是覆盖。
    /// </summary>
    [ConcurrencyCheck]
    public int Version { get; set; }
}
