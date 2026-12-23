using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// P0-02：每条 MES 出站消息入队时冻结完整接口配置快照（目标地址、回执模式/映射、成功状态码、
/// 回查地址、协议版本、超时与重试策略），切换系统配置不改变存量消息的投递与回执解析协议。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270101000001_AddMesOutboxInterfaceConfigSnapshot")]
public sealed class AddMesOutboxInterfaceConfigSnapshot : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "InterfaceConfigSnapshotJson",
            table: "MesOutbox",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "InterfaceConfigSnapshotJson",
            table: "MesOutbox");
    }
}
