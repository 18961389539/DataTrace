using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 任务 14：MES 结构化回执映射配置、投递目标/结构版本锁定、客户回执号与已受理/已入账/业务拒收/待人工核对跟踪。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261231000004_AddMesReceiptAndDeliveryTracking")]
public sealed class AddMesReceiptAndDeliveryTracking : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "MesReceiptMode",
            table: "SystemSettings",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);
        migrationBuilder.AddColumn<string>(
            name: "MesSuccessField",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "success");
        migrationBuilder.AddColumn<string>(
            name: "MesBusinessCodeField",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "code");
        migrationBuilder.AddColumn<string>(
            name: "MesReceiptNoField",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "receiptNo");
        migrationBuilder.AddColumn<string>(
            name: "MesErrorMessageField",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "message");
        migrationBuilder.AddColumn<string>(
            name: "MesRetryableField",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "retryable");
        migrationBuilder.AddColumn<string>(
            name: "MesSuccessValues",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "true,0,OK,SUCCESS");
        migrationBuilder.AddColumn<string>(
            name: "MesAcceptedValues",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "202,ACCEPTED,PENDING,PROCESSING");
        migrationBuilder.AddColumn<string>(
            name: "MesQueryEndpoint",
            table: "SystemSettings",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "MesAcceptedTimeoutMinutes",
            table: "SystemSettings",
            type: "INTEGER",
            nullable: false,
            defaultValue: 30);

        migrationBuilder.AddColumn<int>(
            name: "TargetConfigVersion",
            table: "MesOutbox",
            type: "INTEGER",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "MessageSchemaVersion",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "InterfaceVersion",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "TargetEndpoint",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "CustomerReceiptNo",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "BusinessCode",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "AcceptedAt",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "FinalizedAt",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "MesReceiptMode", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesSuccessField", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesBusinessCodeField", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesReceiptNoField", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesErrorMessageField", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesRetryableField", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesSuccessValues", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesAcceptedValues", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesQueryEndpoint", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MesAcceptedTimeoutMinutes", table: "SystemSettings");

        migrationBuilder.DropColumn(name: "TargetConfigVersion", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "MessageSchemaVersion", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "InterfaceVersion", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "TargetEndpoint", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "CustomerReceiptNo", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "BusinessCode", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "AcceptedAt", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "FinalizedAt", table: "MesOutbox");
    }
}
