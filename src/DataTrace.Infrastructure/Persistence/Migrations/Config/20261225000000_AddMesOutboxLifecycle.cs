using System;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// MES 出站模块：幂等键、首次/响应信息、失败分类、死信与人工处理字段。
/// 状态机由 Pending/Succeeded/Failed 扩展为 Pending/Sending/Sent/RetryWaiting/DeadLetter/ManuallyResolved。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261225000000_AddMesOutboxLifecycle")]
public sealed class AddMesOutboxLifecycle : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "IdempotencyKey",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "StationCode",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "MessageType",
            table: "MesOutbox",
            type: "TEXT",
            nullable: false,
            defaultValue: "session");

        migrationBuilder.AddColumn<DateTime>(
            name: "FirstAttemptAt",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "FailureKind",
            table: "MesOutbox",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "LastResponseStatusCode",
            table: "MesOutbox",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "LastResponseSummary",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "DeadLetteredAt",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ResolvedBy",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ResolvedAt",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ResolveReason",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "IdempotencyKey", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "StationCode", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "MessageType", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "FirstAttemptAt", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "FailureKind", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "LastResponseStatusCode", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "LastResponseSummary", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "DeadLetteredAt", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "ResolvedBy", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "ResolvedAt", table: "MesOutbox");
        migrationBuilder.DropColumn(name: "ResolveReason", table: "MesOutbox");
    }
}
