using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 身份与权限模块：账号权限版本（长连接复核 MCP 令牌撤销/角色/密码变化）与 MCP 令牌累计使用次数。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261224000000_AddIdentityPermissionVersionAndMcpTokenUseCount")]
public sealed class AddIdentityPermissionVersionAndMcpTokenUseCount : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "PermissionVersion",
            table: "AspNetUsers",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "UseCount",
            table: "McpAccessTokens",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "PermissionVersion",
            table: "AspNetUsers");

        migrationBuilder.DropColumn(
            name: "UseCount",
            table: "McpAccessTokens");
    }
}
