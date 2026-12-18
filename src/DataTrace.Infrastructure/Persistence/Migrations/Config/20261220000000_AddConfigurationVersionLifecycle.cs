using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20261220000000_AddConfigurationVersionLifecycle")]
public sealed class AddConfigurationVersionLifecycle : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "BaseVersion",
            table: "ConfigurationRevisions",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ComponentsJson",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ContentHash",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "ImpactScopeJson",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "PublishedAt",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Status",
            table: "ConfigurationRevisions",
            type: "INTEGER",
            nullable: false,
            defaultValue: 2);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "BaseVersion",
            table: "ConfigurationRevisions");

        migrationBuilder.DropColumn(
            name: "ComponentsJson",
            table: "ConfigurationRevisions");

        migrationBuilder.DropColumn(
            name: "ContentHash",
            table: "ConfigurationRevisions");

        migrationBuilder.DropColumn(
            name: "ImpactScopeJson",
            table: "ConfigurationRevisions");

        migrationBuilder.DropColumn(
            name: "PublishedAt",
            table: "ConfigurationRevisions");

        migrationBuilder.DropColumn(
            name: "Status",
            table: "ConfigurationRevisions");
    }
}
