using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

partial class ConfigRepository
{
    public async Task<ConfigurationReviewRecord?> GetConfigurationReviewAsync(
        long reviewId,
        CancellationToken cancellationToken = default)
    {
        var entry = await _db.ConfigurationReviewEntries.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == reviewId, cancellationToken).ConfigureAwait(false);
        return entry is null ? null : ToReviewRecord(entry);
    }

    public async Task<string?> GetConfigurationReviewDraftJsonAsync(
        long reviewId,
        CancellationToken cancellationToken = default)
        => await _db.ConfigurationReviewEntries.AsNoTracking()
            .Where(x => x.Id == reviewId)
            .Select(x => x.DraftSnapshotJson)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<ConfigurationReviewRecord>> GetConfigurationReviewsByDraftAsync(
        long draftId,
        CancellationToken cancellationToken = default)
    {
        var entries = await _db.ConfigurationReviewEntries.AsNoTracking()
            .Where(x => x.DraftId == draftId)
            .OrderByDescending(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return entries.Select(ToReviewRecord).ToList();
    }

    public async Task<IReadOnlyList<ConfigurationReviewRecord>> GetPendingConfigurationReviewsAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = await _db.ConfigurationReviewEntries.AsNoTracking()
            .Where(x => x.Decision == (int)ConfigurationReviewDecision.Pending)
            .OrderBy(x => x.SubmittedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return entries.Select(ToReviewRecord).ToList();
    }

    public async Task<ConfigurationReviewRecord> SaveConfigurationReviewAsync(
        ConfigurationReviewRecord record,
        string? draftSnapshotJson = null,
        CancellationToken cancellationToken = default)
    {
        ConfigurationReviewEntry entry;
        if (record.Id > 0)
        {
            entry = await _db.ConfigurationReviewEntries
                .FirstOrDefaultAsync(x => x.Id == record.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"审核记录 #{record.Id} 不存在");
        }
        else
        {
            entry = new ConfigurationReviewEntry();
            _db.ConfigurationReviewEntries.Add(entry);
        }

        entry.DraftId = record.DraftId;
        entry.BaseVersion = record.BaseVersion;
        entry.SubmittedBy = record.SubmittedBy;
        entry.SubmittedAt = record.SubmittedAt;
        entry.Reviewer = record.Reviewer;
        entry.ReviewedAt = record.ReviewedAt;
        entry.Decision = (int)record.Decision;
        entry.ReviewComment = record.ReviewComment;
        entry.SecondConfirmed = record.SecondConfirmed;
        entry.PublishedBy = record.PublishedBy;
        entry.PublishedAt = record.PublishedAt;
        entry.PublishedRevisionId = record.PublishedRevisionId;
        entry.PublishedVersion = record.PublishedVersion;
        entry.SnapshotHash = record.SnapshotHash;
        entry.RolledBackFromRevisionId = record.RolledBackFromRevisionId;
        if (!string.IsNullOrWhiteSpace(draftSnapshotJson))
        {
            entry.DraftSnapshotJson = draftSnapshotJson;
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return record with { Id = entry.Id };
    }

    public async Task<RecipeRecalculationRun> SaveRecipeRecalculationAsync(
        RecipeRecalculationRun run,
        CancellationToken cancellationToken = default)
    {
        _db.RecipeRecalculationRuns.Add(run);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return run;
    }

    public Task<RecipeRecalculationRun?> GetLatestRecipeRecalculationAsync(
        long draftId,
        CancellationToken cancellationToken = default)
        => _db.RecipeRecalculationRuns.AsNoTracking()
            .Where(x => x.DraftId == draftId)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private static ConfigurationReviewRecord ToReviewRecord(ConfigurationReviewEntry entry)
        => new(
            entry.Id,
            entry.DraftId,
            entry.BaseVersion,
            entry.SubmittedBy,
            entry.SubmittedAt,
            entry.Reviewer,
            entry.ReviewedAt,
            (ConfigurationReviewDecision)entry.Decision,
            entry.ReviewComment,
            entry.SecondConfirmed,
            entry.PublishedBy,
            entry.PublishedAt,
            entry.PublishedRevisionId,
            entry.PublishedVersion,
            entry.SnapshotHash,
            entry.RolledBackFromRevisionId);
}
