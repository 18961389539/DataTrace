using DataTrace.Domain.Enums;
using DataTrace.Domain.Validation;

namespace DataTrace.Tests;

public class WorkOrderRulesTests
{
    [Theory]
    [InlineData("WO-2026-001")]
    [InlineData("工单001")]
    public void Accepts_non_blank_codes(string code)
        => Assert.Null(WorkOrderRules.CodeError(code));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_blank_codes(string? code)
        => Assert.NotNull(WorkOrderRules.CodeError(code));

    [Fact]
    public void Rejects_codes_longer_than_limit()
        => Assert.NotNull(WorkOrderRules.CodeError(new string('A', WorkOrderRules.MaxCodeLength + 1)));

    [Fact]
    public void Planned_quantity_must_positive_when_present()
    {
        Assert.Null(WorkOrderRules.PlannedQuantityError(null));
        Assert.Null(WorkOrderRules.PlannedQuantityError(1));
        Assert.NotNull(WorkOrderRules.PlannedQuantityError(0));
        Assert.NotNull(WorkOrderRules.PlannedQuantityError(-3));
    }

    [Fact]
    public void End_date_cannot_precede_start()
    {
        var start = new DateTime(2026, 10, 28);
        Assert.Null(WorkOrderRules.DateRangeError(start, start));
        Assert.Null(WorkOrderRules.DateRangeError(start, start.AddDays(1)));
        Assert.Null(WorkOrderRules.DateRangeError(start, null));
        Assert.NotNull(WorkOrderRules.DateRangeError(start, start.AddDays(-1)));
    }

    [Fact]
    public void Unknown_status_is_rejected()
    {
        Assert.Null(WorkOrderRules.StatusError(WorkOrderStatus.InProgress));
        Assert.Null(WorkOrderRules.StatusError(WorkOrderStatus.Paused));
        Assert.NotNull(WorkOrderRules.StatusError((WorkOrderStatus)99));
    }

    [Fact]
    public void Completed_order_cannot_be_modified_and_transitions_are_enforced()
    {
        Assert.False(WorkOrderRules.CanModify(WorkOrderStatus.Completed));
        Assert.True(WorkOrderRules.CanModify(WorkOrderStatus.Pending));
        Assert.True(WorkOrderRules.CanModify(WorkOrderStatus.InProgress));
        Assert.True(WorkOrderRules.CanModify(WorkOrderStatus.Paused));

        Assert.True(WorkOrderRules.CanBeCurrent(WorkOrderStatus.Pending));
        Assert.True(WorkOrderRules.CanBeCurrent(WorkOrderStatus.InProgress));
        Assert.True(WorkOrderRules.CanBeCurrent(WorkOrderStatus.Paused));
        Assert.False(WorkOrderRules.CanBeCurrent(WorkOrderStatus.Completed));
        Assert.False(WorkOrderRules.CanBeCurrent(WorkOrderStatus.Cancelled));

        Assert.True(WorkOrderRules.CanPause(WorkOrderStatus.InProgress));
        Assert.False(WorkOrderRules.CanPause(WorkOrderStatus.Paused));
        Assert.True(WorkOrderRules.CanComplete(WorkOrderStatus.InProgress));
        Assert.True(WorkOrderRules.CanComplete(WorkOrderStatus.Paused));
        Assert.False(WorkOrderRules.CanComplete(WorkOrderStatus.Completed));
    }

    [Fact]
    public void Switch_reason_must_be_non_empty_and_within_limit()
    {
        Assert.NotNull(WorkOrderRules.SwitchReasonError(null));
        Assert.NotNull(WorkOrderRules.SwitchReasonError("   "));
        Assert.NotNull(WorkOrderRules.SwitchReasonError(new string('A', WorkOrderRules.MaxSwitchReasonLength + 1)));
        Assert.Null(WorkOrderRules.SwitchReasonError("上一批次完工切换"));
    }

    [Fact]
    public void Progress_computes_produced_remaining_and_variance()
    {
        var p1 = new DataTrace.Application.Runtime.WorkOrderProgress(100, 60, 55, 5, 60, 0, 10);
        Assert.Equal(60, p1.ProducedQuantity);
        Assert.Equal(40, p1.RemainingQuantity);
        Assert.Equal(-40, p1.Variance);

        var p2 = new DataTrace.Application.Runtime.WorkOrderProgress(50, 55, 55, 0, 55, 0, 0);
        Assert.Equal(55, p2.ProducedQuantity);
        Assert.Equal(0, p2.RemainingQuantity);
        Assert.Equal(5, p2.Variance);
    }
}

public class ProductModelRulesTests
{
    [Fact]
    public void Empty_model_is_allowed()
    {
        Assert.Null(ProductModelRules.Error(null));
        Assert.Null(ProductModelRules.Error("   "));
        Assert.Null(ProductModelRules.Error("A100"));
    }

    [Fact]
    public void Model_longer_than_limit_is_rejected()
        => Assert.NotNull(ProductModelRules.Error(new string('A', ProductModelRules.MaxLength + 1)));
}
