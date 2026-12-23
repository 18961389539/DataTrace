using DataTrace.Domain.Entities;

namespace DataTrace.Application.Configuration;

/// <summary>
/// 批量点位变更中的一项：保存/更新一个点位，或删除一个点位；每项带自己的审计内容。
/// 整批由配置写入服务在同一个事务、同一个配置版本和同一次发布中提交。
/// </summary>
public sealed record TagBatchChange(TagDefinition? Tag, int? DeleteId, ConfigAudit Audit)
{
    public bool IsDelete => Tag is null && DeleteId is > 0;

    public static TagBatchChange Save(TagDefinition tag, ConfigAudit audit)
    {
        ArgumentNullException.ThrowIfNull(tag);
        ArgumentNullException.ThrowIfNull(audit);
        return new TagBatchChange(tag, null, audit);
    }

    public static TagBatchChange Delete(int id, ConfigAudit audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        return new TagBatchChange(null, id, audit);
    }
}
