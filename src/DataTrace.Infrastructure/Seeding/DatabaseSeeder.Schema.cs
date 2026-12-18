using System.Security.Cryptography;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Identity;
using DataTrace.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Seeding;

partial class DatabaseSeeder
{
    private async Task EnsureAuditLogSchemaAsync(CancellationToken cancellationToken)
    {
        // EnsureCreated does not create tables in a non-empty legacy database.
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "AuditLogs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_AuditLogs" PRIMARY KEY AUTOINCREMENT,
                "Time" TEXT NOT NULL,
                "UserName" TEXT NOT NULL,
                "Action" TEXT NOT NULL,
                "EntityType" TEXT NOT NULL,
                "EntityKey" TEXT NULL,
                "OldValue" TEXT NULL,
                "NewValue" TEXT NULL,
                "Outcome" TEXT NOT NULL DEFAULT 'Success',
                "Source" TEXT NOT NULL DEFAULT 'Legacy / unknown',
                "SourceIp" TEXT NULL,
                "CorrelationId" TEXT NULL
            )
            """,
            cancellationToken).ConfigureAwait(false);

        var outcomeColumnMissing = !SqliteSchema.ColumnExists(_db, "AuditLogs", "Outcome");
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AuditLogs", "Outcome",
            """ALTER TABLE "AuditLogs" ADD COLUMN "Outcome" TEXT NOT NULL DEFAULT 'Success'""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AuditLogs", "Source",
            """ALTER TABLE "AuditLogs" ADD COLUMN "Source" TEXT NOT NULL DEFAULT 'Legacy / unknown'""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AuditLogs", "SourceIp",
            """ALTER TABLE "AuditLogs" ADD COLUMN "SourceIp" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AuditLogs", "CorrelationId",
            """ALTER TABLE "AuditLogs" ADD COLUMN "CorrelationId" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        if (outcomeColumnMissing)
        {
            await _db.Database.ExecuteSqlRawAsync(
                """UPDATE "AuditLogs" SET "Outcome" = 'Failure' WHERE "Action" = 'LoginFailed' AND "Outcome" = 'Success'""",
                cancellationToken).ConfigureAwait(false);
        }
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AuditLogs_Time" ON "AuditLogs" ("Time")""",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureAlarmSchemaAsync(CancellationToken cancellationToken)
    {
        // EnsureCreated 不会给已经有表的配置库补新表。报警要能跨重启留下来，这张表必须自己建。
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "AlarmIncidents" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_AlarmIncidents" PRIMARY KEY AUTOINCREMENT,
                "Key" TEXT NOT NULL,
                "Kind" INTEGER NOT NULL,
                "Severity" INTEGER NOT NULL DEFAULT 0,
                "Status" INTEGER NOT NULL DEFAULT 0,
                "Message" TEXT NOT NULL,
                "RaisedAt" TEXT NOT NULL,
                "LastOccurredAt" TEXT NULL,
                "OccurrenceCount" INTEGER NOT NULL DEFAULT 1,
                "DedupKey" TEXT NULL,
                "OccurrenceWindowStart" TEXT NULL,
                "OccurrenceWindowEnd" TEXT NULL,
                "StationId" INTEGER NULL,
                "TagDefinitionId" INTEGER NULL,
                "RecipeCode" TEXT NULL,
                "DeviceId" TEXT NULL,
                "DeviceState" TEXT NULL,
                "AcknowledgedAt" TEXT NULL,
                "AcknowledgedBy" TEXT NULL,
                "InvestigatingAt" TEXT NULL,
                "InvestigatingBy" TEXT NULL,
                "ClearedAt" TEXT NULL,
                "SuppressedAt" TEXT NULL,
                "SuppressedBy" TEXT NULL,
                "SuppressReason" TEXT NULL,
                "SuppressedUntil" TEXT NULL,
                "EscalatedAt" TEXT NULL,
                "EscalatedBy" TEXT NULL,
                "EscalationReason" TEXT NULL,
                "EscalationLevel" INTEGER NOT NULL DEFAULT 0,
                "ClosedAt" TEXT NULL,
                "ClosedBy" TEXT NULL,
                "CloseReason" TEXT NULL,
                "CollectRecordMonthKey" TEXT NULL,
                "CollectRecordId" INTEGER NULL,
                "QualityIncidentId" INTEGER NULL
            )
            """,
            cancellationToken).ConfigureAwait(false);

        // 旧库升级：补齐七态状态机、去重与审计需要的列。
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "Severity",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "Severity" INTEGER NOT NULL DEFAULT 0""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "Status",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "Status" INTEGER NOT NULL DEFAULT 0""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "LastOccurredAt",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "LastOccurredAt" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "OccurrenceCount",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "OccurrenceCount" INTEGER NOT NULL DEFAULT 1""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "DedupKey",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "DedupKey" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "OccurrenceWindowStart",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "OccurrenceWindowStart" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "OccurrenceWindowEnd",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "OccurrenceWindowEnd" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "StationId",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "StationId" INTEGER NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "TagDefinitionId",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "TagDefinitionId" INTEGER NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "RecipeCode",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "RecipeCode" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "DeviceId",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "DeviceId" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "DeviceState",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "DeviceState" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "InvestigatingAt",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "InvestigatingAt" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "InvestigatingBy",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "InvestigatingBy" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "SuppressedAt",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "SuppressedAt" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "SuppressedBy",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "SuppressedBy" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "SuppressReason",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "SuppressReason" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "SuppressedUntil",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "SuppressedUntil" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "EscalatedAt",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "EscalatedAt" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "EscalatedBy",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "EscalatedBy" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "EscalationReason",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "EscalationReason" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "EscalationLevel",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "EscalationLevel" INTEGER NOT NULL DEFAULT 0""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "ClosedAt",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "ClosedAt" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "ClosedBy",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "ClosedBy" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "CloseReason",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "CloseReason" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "CollectRecordMonthKey",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "CollectRecordMonthKey" TEXT NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "CollectRecordId",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "CollectRecordId" INTEGER NULL""",
            cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "AlarmIncidents", "QualityIncidentId",
            """ALTER TABLE "AlarmIncidents" ADD COLUMN "QualityIncidentId" INTEGER NULL""",
            cancellationToken).ConfigureAwait(false);

        // 旧行没有显式状态：按时间戳推导一次，之后新流转都由状态机写 Status。
        await _db.Database.ExecuteSqlRawAsync(
            """
            UPDATE "AlarmIncidents"
               SET "Status" = CASE
                    WHEN "ClosedAt" IS NOT NULL THEN 4
                    WHEN "SuppressedAt" IS NOT NULL THEN 5
                    WHEN "EscalatedAt" IS NOT NULL THEN 6
                    WHEN "AcknowledgedAt" IS NOT NULL AND "ClearedAt" IS NOT NULL THEN 3
                    WHEN "ClearedAt" IS NOT NULL THEN 3
                    WHEN "AcknowledgedAt" IS NOT NULL THEN 1
                    ELSE 0 END
             WHERE "Status" = 0
               AND ("ClosedAt" IS NOT NULL OR "SuppressedAt" IS NOT NULL OR "EscalatedAt" IS NOT NULL
                    OR "ClearedAt" IS NOT NULL OR "AcknowledgedAt" IS NOT NULL)
            """,
            cancellationToken).ConfigureAwait(false);

        await _db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AlarmIncidents_RaisedAt" ON "AlarmIncidents" ("RaisedAt")""",
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AlarmIncidents_DedupKey" ON "AlarmIncidents" ("DedupKey")""",
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AlarmIncidents_Key" ON "AlarmIncidents" ("Key")""",
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AlarmIncidents_Status_RaisedAt" ON "AlarmIncidents" ("Status", "RaisedAt")""",
            cancellationToken).ConfigureAwait(false);

        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "AlarmIncidentTransitions" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_AlarmIncidentTransitions" PRIMARY KEY AUTOINCREMENT,
                "IncidentId" INTEGER NOT NULL,
                "FromStatus" INTEGER NOT NULL,
                "ToStatus" INTEGER NOT NULL,
                "Trigger" TEXT NOT NULL,
                "Actor" TEXT NOT NULL,
                "OccurredAt" TEXT NOT NULL,
                "Reason" TEXT NULL,
                "DeviceState" TEXT NULL,
                "CollectRecordMonthKey" TEXT NULL,
                "CollectRecordId" INTEGER NULL,
                "QualityIncidentId" INTEGER NULL,
                "Source" TEXT NOT NULL,
                CONSTRAINT "FK_AlarmIncidentTransitions_AlarmIncidents_IncidentId"
                    FOREIGN KEY ("IncidentId") REFERENCES "AlarmIncidents" ("Id") ON DELETE CASCADE
            )
            """,
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AlarmIncidentTransitions_IncidentId_OccurredAt" ON "AlarmIncidentTransitions" ("IncidentId", "OccurredAt")""",
            cancellationToken).ConfigureAwait(false);

        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "AlarmOccurrenceEvidences" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_AlarmOccurrenceEvidences" PRIMARY KEY AUTOINCREMENT,
                "IncidentId" INTEGER NOT NULL,
                "OccurrenceIndex" INTEGER NOT NULL,
                "OccurredAt" TEXT NOT NULL,
                "Kind" INTEGER NOT NULL,
                "Message" TEXT NOT NULL,
                "DedupKey" TEXT NULL,
                "WindowStart" TEXT NULL,
                "WindowEnd" TEXT NULL,
                "StationId" INTEGER NULL,
                "TagDefinitionId" INTEGER NULL,
                "RecipeCode" TEXT NULL,
                "DeviceId" TEXT NULL,
                "DeviceState" TEXT NULL,
                "RawValue" TEXT NULL,
                "CollectRecordMonthKey" TEXT NULL,
                "CollectRecordId" INTEGER NULL,
                CONSTRAINT "FK_AlarmOccurrenceEvidences_AlarmIncidents_IncidentId"
                    FOREIGN KEY ("IncidentId") REFERENCES "AlarmIncidents" ("Id") ON DELETE CASCADE
            )
            """,
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AlarmOccurrenceEvidences_IncidentId_OccurredAt" ON "AlarmOccurrenceEvidences" ("IncidentId", "OccurredAt")""",
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_AlarmOccurrenceEvidences_IncidentId_OccurrenceIndex" ON "AlarmOccurrenceEvidences" ("IncidentId", "OccurrenceIndex")""",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureQualityIncidentSchemaAsync(CancellationToken cancellationToken)
    {
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "QualityIncidents" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_QualityIncidents" PRIMARY KEY AUTOINCREMENT,
                "RequestId" TEXT NOT NULL,
                "IncidentNumber" TEXT NOT NULL,
                "Title" TEXT NOT NULL,
                "Description" TEXT NOT NULL,
                "Severity" INTEGER NOT NULL,
                "Status" INTEGER NOT NULL,
                "StationId" INTEGER NULL,
                "StationCode" TEXT NOT NULL,
                "RecipeCode" TEXT NOT NULL,
                "ScopeFrom" TEXT NULL,
                "ScopeTo" TEXT NULL,
                "SourceAlarmId" INTEGER NULL,
                "CreatedBy" TEXT NOT NULL,
                "Owner" TEXT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                "Version" INTEGER NOT NULL,
                "WorkflowStep" INTEGER NOT NULL DEFAULT 0,
                "StepUpdatedAt" TEXT NULL,
                "TemporaryMeasures" TEXT NULL,
                "TemporaryMeasuresAt" TEXT NULL,
                "TemporaryMeasuresBy" TEXT NULL,
                "RootCauseCategory" TEXT NULL,
                "RootCauseAnalysis" TEXT NULL,
                "RootCauseAnalyzedAt" TEXT NULL,
                "RootCauseAnalyzedBy" TEXT NULL,
                "CorrectiveActions" TEXT NULL,
                "CorrectiveActionDueAt" TEXT NULL,
                "CorrectiveActionsAt" TEXT NULL,
                "CorrectiveActionsBy" TEXT NULL,
                "VerificationResult" TEXT NULL,
                "VerifiedAt" TEXT NULL,
                "VerifiedBy" TEXT NULL,
                "ReviewedAt" TEXT NULL,
                "ReviewedBy" TEXT NULL,
                "ClosedAt" TEXT NULL,
                "ClosedBy" TEXT NULL,
                "CloseReason" TEXT NULL
            )
            """,
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "QualityIncidentEvidence" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_QualityIncidentEvidence" PRIMARY KEY AUTOINCREMENT,
                "IncidentId" INTEGER NOT NULL,
                "MonthKey" TEXT NOT NULL,
                "RecordId" INTEGER NOT NULL,
                "Purpose" INTEGER NOT NULL,
                "SerialNo" TEXT NOT NULL,
                "PalletCode" TEXT NOT NULL,
                "StationCode" TEXT NOT NULL,
                "RecipeCode" TEXT NOT NULL,
                "TriggerTime" TEXT NOT NULL,
                "Judgement" INTEGER NOT NULL,
                "ResultCode" INTEGER NOT NULL,
                "TagSnapshotJson" TEXT NOT NULL,
                CONSTRAINT "FK_QualityIncidentEvidence_QualityIncidents_IncidentId"
                    FOREIGN KEY ("IncidentId") REFERENCES "QualityIncidents" ("Id") ON DELETE CASCADE
            )
            """,
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "QualityIncidentActivities" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_QualityIncidentActivities" PRIMARY KEY AUTOINCREMENT,
                "IncidentId" INTEGER NOT NULL,
                "Kind" INTEGER NOT NULL,
                "FromStatus" INTEGER NULL,
                "ToStatus" INTEGER NULL,
                "CauseCategory" TEXT NULL,
                "ActionTaken" TEXT NULL,
                "VerificationResult" TEXT NULL,
                "Comment" TEXT NULL,
                "Actor" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                CONSTRAINT "FK_QualityIncidentActivities_QualityIncidents_IncidentId"
                    FOREIGN KEY ("IncidentId") REFERENCES "QualityIncidents" ("Id") ON DELETE CASCADE
            )
            """,
            cancellationToken).ConfigureAwait(false);
        // 旧库升级：补齐九步工作流所需列，并按原 4 态回填当前步骤。
        foreach (var (column, ddl) in new (string Column, string Ddl)[]
        {
            ("WorkflowStep", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"WorkflowStep\" INTEGER NOT NULL DEFAULT 0"),
            ("StepUpdatedAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"StepUpdatedAt\" TEXT NULL"),
            ("TemporaryMeasures", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"TemporaryMeasures\" TEXT NULL"),
            ("TemporaryMeasuresAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"TemporaryMeasuresAt\" TEXT NULL"),
            ("TemporaryMeasuresBy", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"TemporaryMeasuresBy\" TEXT NULL"),
            ("RootCauseCategory", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"RootCauseCategory\" TEXT NULL"),
            ("RootCauseAnalysis", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"RootCauseAnalysis\" TEXT NULL"),
            ("RootCauseAnalyzedAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"RootCauseAnalyzedAt\" TEXT NULL"),
            ("RootCauseAnalyzedBy", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"RootCauseAnalyzedBy\" TEXT NULL"),
            ("CorrectiveActions", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"CorrectiveActions\" TEXT NULL"),
            ("CorrectiveActionDueAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"CorrectiveActionDueAt\" TEXT NULL"),
            ("CorrectiveActionsAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"CorrectiveActionsAt\" TEXT NULL"),
            ("CorrectiveActionsBy", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"CorrectiveActionsBy\" TEXT NULL"),
            ("VerificationResult", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"VerificationResult\" TEXT NULL"),
            ("VerifiedAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"VerifiedAt\" TEXT NULL"),
            ("VerifiedBy", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"VerifiedBy\" TEXT NULL"),
            ("ReviewedAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"ReviewedAt\" TEXT NULL"),
            ("ReviewedBy", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"ReviewedBy\" TEXT NULL"),
            ("ClosedAt", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"ClosedAt\" TEXT NULL"),
            ("ClosedBy", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"ClosedBy\" TEXT NULL"),
            ("CloseReason", "ALTER TABLE \"QualityIncidents\" ADD COLUMN \"CloseReason\" TEXT NULL")
        })
        {
            await SqliteSchema.AddColumnIfMissingAsync(_db, "QualityIncidents", column, ddl, cancellationToken).ConfigureAwait(false);
        }

        await _db.Database.ExecuteSqlRawAsync(
            """
            UPDATE "QualityIncidents"
               SET "WorkflowStep" = CASE "Status"
                    WHEN 3 THEN 8
                    WHEN 2 THEN 7
                    WHEN 1 THEN 3
                    ELSE 2
                   END
             WHERE "WorkflowStep" = 0
            """,
            cancellationToken).ConfigureAwait(false);

        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_QualityIncidents_IncidentNumber"
                ON "QualityIncidents" ("IncidentNumber");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_QualityIncidents_RequestId"
                ON "QualityIncidents" ("RequestId");
            CREATE INDEX IF NOT EXISTS "IX_QualityIncidents_Status_UpdatedAt"
                ON "QualityIncidents" ("Status", "UpdatedAt");
            CREATE INDEX IF NOT EXISTS "IX_QualityIncidents_Owner_Status"
                ON "QualityIncidents" ("Owner", "Status");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_QualityIncidentEvidence_IncidentId_MonthKey_RecordId"
                ON "QualityIncidentEvidence" ("IncidentId", "MonthKey", "RecordId");
            CREATE INDEX IF NOT EXISTS "IX_QualityIncidentEvidence_MonthKey_RecordId"
                ON "QualityIncidentEvidence" ("MonthKey", "RecordId");
            CREATE INDEX IF NOT EXISTS "IX_QualityIncidentActivities_IncidentId_CreatedAt"
                ON "QualityIncidentActivities" ("IncidentId", "CreatedAt");
            """,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 点位不再有编码。老库把空名称补成原来的编码，重名的加上后缀，然后删掉 Code 列。
    /// 新库由模型直接建出 (工站, 名称) 唯一索引，这里看到没有 Code 列就跳过。
    /// </summary>
    private async Task RemoveTagCodesAsync(CancellationToken cancellationToken)
    {
        if (!SqliteSchema.ColumnExists(_db, "Tags", "Code"))
        {
            return;
        }

        var rows = new List<(int Id, int StationId, string Name, string Code)>();
        var connection = _db.Database.GetDbConnection();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """SELECT "Id", "StationId", "Name", "Code" FROM "Tags" ORDER BY "Id" """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.IsDBNull(2) ? "" : reader.GetString(2),
                    reader.IsDBNull(3) ? "" : reader.GetString(3)));
            }
        }

        var seen = new HashSet<(int StationId, string Name)>();
        foreach (var row in rows)
        {
            var name = string.IsNullOrWhiteSpace(row.Name)
                ? (string.IsNullOrWhiteSpace(row.Code) ? $"点位{row.Id}" : row.Code.Trim())
                : row.Name.Trim();
            if (!seen.Add((row.StationId, name.ToLowerInvariant())))
            {
                var suffix = string.IsNullOrWhiteSpace(row.Code) ? row.Id.ToString() : row.Code.Trim();
                var n = 2;
                var candidate = $"{name} ({suffix})";
                while (!seen.Add((row.StationId, candidate.ToLowerInvariant())))
                {
                    candidate = $"{name} ({suffix}-{n++})";
                }

                name = candidate;
            }

            if (string.Equals(name, row.Name, StringComparison.Ordinal))
            {
                continue;
            }

            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "Tags" SET "Name" = {name} WHERE "Id" = {row.Id}""",
                cancellationToken).ConfigureAwait(false);
        }

        SqliteSchema.DropColumnIfPresent(_db, "Tags", "Code");
        await _db.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_Tags_StationId_Name" ON "Tags" ("StationId", "Name")""",
            cancellationToken).ConfigureAwait(false);
    }
}
