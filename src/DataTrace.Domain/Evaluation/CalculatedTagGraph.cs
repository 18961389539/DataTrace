using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Evaluation;

/// <summary>计算点位配置校验问题。</summary>
public sealed record CalculationIssue(int TagId, string TagName, string Message);

/// <summary>计算点位救援/依赖图结果。</summary>
public sealed class CalculationPlan
{
    public IReadOnlyList<CalculationIssue> Issues { get; init; } = [];
    public IReadOnlyList<TagDefinition> OrderedComputedTags { get; init; } = [];
    public bool IsValid => Issues.Count == 0;
}

/// <summary>单个计算点位的求值结果。</summary>
public readonly record struct ComputedTagValue(bool Ok, double? Value, string? Error);

/// <summary>
/// 计算点位依赖图：负责表达式白名单校验、未知引用检查、循环依赖检测、拓扑排序与运行期求值。
/// 条件采集表达式复用同一套白名单引擎做校验。
/// </summary>
public static class CalculatedTagGraph
{
    public static CalculationPlan Build(IReadOnlyList<TagDefinition> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var issues = new List<CalculationIssue>();
        var byName = new Dictionary<string, TagDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            var name = (tag.Name ?? "").Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (!byName.TryAdd(name, tag))
            {
                issues.Add(new CalculationIssue(tag.Id, name, $"点位名称「{name}」重复，无法作为表达式变量引用"));
            }
        }

        var allowedNames = byName.Keys.ToList();
        var dependencies = new Dictionary<int, List<TagDefinition>>();
        foreach (var tag in tags)
        {
            var name = (tag.Name ?? "").Trim();
            if (tag.Source == TagDataSource.Computed)
            {
                var expressionError = TagExpressionEngine.Validate(tag.Expression, allowedNames, out var referenced);
                if (expressionError is not null)
                {
                    issues.Add(new CalculationIssue(tag.Id, name, $"计算表达式错误：{expressionError}"));
                }
                else
                {
                    var deps = new List<TagDefinition>();
                    foreach (var reference in referenced)
                    {
                        if (byName.TryGetValue(reference, out var dependency))
                        {
                            if (dependency.Source == TagDataSource.Computed)
                            {
                                deps.Add(dependency);
                            }
                        }
                    }

                    dependencies[tag.Id] = deps;
                }
            }

            if (!string.IsNullOrWhiteSpace(tag.ConditionExpression))
            {
                var conditionError = TagExpressionEngine.Validate(tag.ConditionExpression, allowedNames, out var conditionReferences);
                if (conditionError is not null)
                {
                    issues.Add(new CalculationIssue(tag.Id, name, $"条件采集表达式错误：{conditionError}"));
                }
                else if (conditionReferences.Any(r => string.Equals(r, name, StringComparison.OrdinalIgnoreCase)))
                {
                    issues.Add(new CalculationIssue(tag.Id, name, "条件采集表达式不能引用点位自身"));
                }
            }
        }

        // DFS 拓扑排序并检测环
        var state = new Dictionary<int, int>(); // 0=未访问 1=访问中 2=完成
        var ordered = new List<TagDefinition>();
        var reportedCycles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = new List<TagDefinition>();

        void Visit(TagDefinition tag)
        {
            if (!state.TryGetValue(tag.Id, out var current))
            {
                current = 0;
            }

            if (current == 2)
            {
                return;
            }

            if (current == 1)
            {
                var start = path.FindIndex(t => t.Id == tag.Id);
                var cycleMembers = start >= 0 ? path.Skip(start).ToList() : [tag];
                var cycleNames = cycleMembers.Select(t => t.Name).Append(tag.Name).ToList();
                var pathText = string.Join("→", cycleNames);
                // 环上每个点位都要挂出问题：保存任意一个成员时，仓储都能按自身 Id/名称拦下。
                foreach (var member in cycleMembers)
                {
                    var key = $"{member.Id}:{pathText}";
                    if (reportedCycles.Add(key))
                    {
                        issues.Add(new CalculationIssue(member.Id, member.Name, $"检测到循环依赖：{pathText}"));
                    }
                }

                return;
            }

            state[tag.Id] = 1;
            path.Add(tag);
            if (dependencies.TryGetValue(tag.Id, out var deps))
            {
                foreach (var dependency in deps)
                {
                    Visit(dependency);
                }
            }

            path.RemoveAt(path.Count - 1);
            state[tag.Id] = 2;
            ordered.Add(tag);
        }

        foreach (var tag in tags.Where(t => t.Source == TagDataSource.Computed))
        {
            Visit(tag);
        }

        return new CalculationPlan
        {
            Issues = issues,
            // 有环时不返回执行顺序，避免调用方按不确定顺序求值
            OrderedComputedTags = issues.Any(i => i.Message.StartsWith("检测到循环依赖", StringComparison.Ordinal))
                ? []
                : ordered
        };
    }

    public static string? Validate(IReadOnlyList<TagDefinition> tags, out CalculationPlan plan)
    {
        plan = Build(tags);
        return plan.Issues.FirstOrDefault()?.Message;
    }

    public static bool TryEvaluate(TagDefinition tag, IReadOnlyDictionary<string, double?> variables, out ComputedTagValue result)
    {
        if (tag.Source != TagDataSource.Computed)
        {
            result = new ComputedTagValue(false, null, "该点位不是计算点位");
            return false;
        }

        if (string.IsNullOrWhiteSpace(tag.Expression))
        {
            result = new ComputedTagValue(false, null, "计算点位未配置表达式");
            return false;
        }

        var evaluation = TagExpressionEngine.Evaluate(tag.Expression, variables, out _);
        if (!evaluation.Ok)
        {
            result = new ComputedTagValue(false, null, evaluation.Error ?? "表达式求值失败");
            return false;
        }

        result = new ComputedTagValue(true, evaluation.Value, null);
        return true;
    }

    /// <summary>
    /// 按依赖顺序求值全部启用的计算点位。入参 variables 为已解码点位的工程值（按点位名称）；
    /// 计算点位的结果会写回同一字典副本，供下游计算点位与条件表达式引用。
    /// </summary>
    public static IReadOnlyDictionary<int, ComputedTagValue> EvaluateAll(
        IReadOnlyList<TagDefinition> tags,
        IReadOnlyDictionary<string, double?> variables)
    {
        var plan = Build(tags);
        var working = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in variables)
        {
            working[pair.Key] = pair.Value;
        }

        var results = new Dictionary<int, ComputedTagValue>();
        if (plan.Issues.Any(i => i.Message.StartsWith("检测到循环依赖", StringComparison.Ordinal)))
        {
            foreach (var tag in tags.Where(t => t.Source == TagDataSource.Computed))
            {
                results[tag.Id] = new ComputedTagValue(false, null, "检测到循环依赖，无法求值");
            }

            return results;
        }

        foreach (var tag in plan.OrderedComputedTags.Where(t => t.Enabled))
        {
            if (TryEvaluate(tag, working, out var value) && value.Ok)
            {
                results[tag.Id] = value;
                working[tag.Name.Trim()] = value.Value;
            }
            else
            {
                results[tag.Id] = value;
                working[tag.Name.Trim()] = null;
            }
        }

        return results;
    }
}
