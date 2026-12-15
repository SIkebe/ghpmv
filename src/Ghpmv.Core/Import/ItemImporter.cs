using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Snapshot;

namespace Ghpmv.Core.Import;

/// <summary>
/// Imports a snapshot's items into a target project (M4): adds Issue/PR items through
/// the repository mapping, recreates draft issues (with an attribution note and mapped
/// assignees), applies field values via the option/iteration id maps of
/// <see cref="ImportResult"/>, restores item order with <c>updateProjectV2ItemPosition</c>
/// and re-archives archived items. Progress of created items is persisted to
/// <see cref="ImportLog"/> in <c>resume-state.db</c> after every item so a re-run resumes
/// without duplicating items.
/// </summary>
public sealed class ItemImporter
{
    /// <summary>The built-in Title field is set through item content, never via updateProjectV2ItemFieldValue.</summary>
    private const string TitleFieldName = "Title";

    private readonly GitHubGraphQLClient _client;
    private readonly Dictionary<string, string?> _userIdCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _useContentMembership = true;

    public ItemImporter(GitHubGraphQLClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <summary>Source "org/repo" → target "org/repo" mapping for Issue/PR items. Items whose repository is unmapped are skipped with a warning.</summary>
    public IReadOnlyDictionary<string, string> RepositoryMapping { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Source login → target login mapping for draft issue assignees. Unmapped assignees are dropped with a warning.</summary>
    public IReadOnlyDictionary<string, string> UserMapping { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Invoked with a human-readable progress message for each item and stage.</summary>
    public Action<string>? OnProgress { get; set; }

    /// <summary>
    /// Reapplies field values for items already recorded as complete. Existing-project
    /// updates use this because field option reconciliation can replace option IDs.
    /// </summary>
    public bool ReapplyCompletedFieldValues { get; init; }

    /// <summary>
    /// Imports all snapshot items into the project identified by <paramref name="target"/>.
    /// The resume log is read from and written to <paramref name="logDirectory"/>.
    /// </summary>
    public async Task<ItemImportResult> ImportAsync(ProjectSnapshot snapshot, ImportResult target, string logDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        using var projectScope = MigrationDiagnostics.Begin((MigrationDiagnostics.Current ?? new()) with
        {
            Source = MigrationDiagnostics.Source(snapshot),
            Target = (MigrationDiagnostics.Current?.Target ?? new()) with { Number = target.ProjectNumber, Id = target.ProjectId },
            Stage = "importing-items",
            Element = new() { Kind = "Project", TargetId = target.ProjectId },
        });

        var snapshotFingerprint = ImportLog.ComputeSnapshotFingerprint(snapshot);
        var log = await ImportLog.LoadAsync(logDirectory, cancellationToken).ConfigureAwait(false);
        if (log is not null
            && (!string.Equals(log.ProjectId, target.ProjectId, StringComparison.Ordinal)
                || !string.Equals(log.SourceSnapshotFingerprint, snapshotFingerprint, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"{ImportLog.FileName} in '{logDirectory}' belongs to a different source snapshot or target project. Use a separate log directory or restore the matching snapshot and target before resuming.");
        }

        log ??= new ImportLog
        {
            ProjectId = target.ProjectId,
            SourceSnapshotFingerprint = snapshotFingerprint,
        };

        var warnings = new List<string>();
        var items = snapshot.Items.OrderBy(i => i.Position).ToList();
        var issueFields = snapshot.Fields
            .Where(field => field.IssueField is not null)
            .ToDictionary(field => field.Name, StringComparer.Ordinal);
        var total = items.Count;
        var created = 0;
        var resumed = 0;
        var alreadyComplete = 0;
        var skipped = 0;
        string? draftCreatorId = null;
        string[]? initialDraftIds = null;

        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var stateKey = BuildItemStateKey(item);
            using var itemScope = MigrationDiagnostics.ForItem(item, log.ItemStates.GetValueOrDefault(stateKey)?.TargetItemId,
                item.Repository is { } repository ? RepositoryMapping.GetValueOrDefault(repository) : null, "import-item");
            try
            {
                var key = item.Position.ToString(CultureInfo.InvariantCulture);
                var label = DescribeItem(item);
                var prefix = string.Create(CultureInfo.InvariantCulture, $"[{index + 1}/{total}]");
                IReadOnlyList<string>? draftAssigneeIds = null;
                if (item is { Type: "DRAFT_ISSUE", Draft: not null })
                {
                    draftAssigneeIds = await ResolveAssigneeIdsAsync(item.Draft, warnings, cancellationToken).ConfigureAwait(false);
                }
                var targetContentIdentity = GetTargetContentIdentity(item, draftAssigneeIds);

                if (log.ItemStates.TryGetValue(stateKey, out var existingState)
                    && !string.Equals(existingState.TargetContentIdentity, targetContentIdentity, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"{label}: the target content mapping no longer matches the identity recorded in {ImportLog.FileName}. Restore the original repository or user mapping, or use a separate log directory.");
                }

                if (log.ItemStates.TryGetValue(stateKey, out var completedState)
                    && completedState.FieldValuesApplied
                    && !ReapplyCompletedFieldValues)
                {
                    if (completedState.PositionApplied && completedState.ArchiveApplied)
                    {
                        OnProgress?.Invoke($"{prefix} {label}: already complete.");
                        alreadyComplete++;
                    }
                    else
                    {
                        OnProgress?.Invoke($"{prefix} {label}: content and field values already complete; resuming later stages.");
                        resumed++;
                    }
                    continue;
                }

                var temporarilyUnarchived = false;
                OnProgress?.Invoke($"{prefix} Importing or resuming {label}...");
                var hasPendingDraft = log.PendingDrafts.ContainsKey(key);
                var hasPendingContent = log.PendingContents.ContainsKey(key);
                var expectsDraft = item is { Type: "DRAFT_ISSUE", Draft: not null };
                var expectsContent = item.Type is "ISSUE" or "PULL_REQUEST";
                if ((hasPendingDraft && !expectsDraft)
                    || (hasPendingContent && !expectsContent)
                    || (hasPendingDraft && hasPendingContent))
                {
                    throw new InvalidOperationException(
                        $"Pending operation at item position {key} does not match the current snapshot item type '{item.Type}'. Restore the original snapshot or reconcile the target manually.");
                }

                var resumedPendingOperation = hasPendingDraft || hasPendingContent;
                try
                {
                    string? itemId = completedState?.TargetItemId;
                    PendingDraftOperation? pendingDraft = null;
                    if (itemId is null && item is { Type: "DRAFT_ISSUE", Draft: not null })
                    {
                        var body = BuildDraftBody(item.Draft);
                        var assigneeIds = draftAssigneeIds ?? [];
                        if (log.PendingDrafts.TryGetValue(key, out pendingDraft))
                        {
                            if (!string.Equals(pendingDraft.Title, item.Draft.Title, StringComparison.Ordinal)
                                || !string.Equals(NormalizeDraftBody(pendingDraft.Body), NormalizeDraftBody(body), StringComparison.Ordinal)
                                || pendingDraft.AssigneeIds is null
                                || !pendingDraft.AssigneeIds.SequenceEqual(assigneeIds, StringComparer.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"Pending draft operation '{pendingDraft.OperationId}' no longer matches {label}. Restore the original snapshot or reconcile the target manually.");
                            }

                            itemId = await ReconcilePendingDraftAsync(
                                target.ProjectId,
                                pendingDraft,
                                log.Items.Values,
                                cancellationToken).ConfigureAwait(false);
                            OnProgress?.Invoke($"{prefix} {label}: reconciled the pending create operation to target item '{itemId}'.");
                        }
                        else
                        {
                            draftCreatorId ??= await GetDraftCreatorIdAsync(cancellationToken).ConfigureAwait(false);
                            // Exclude even Drafts edited after this scan. Later creates are excluded by log.Items.
                            initialDraftIds ??= await ReadDraftBaselineAsync(target.ProjectId, log.Items.Values, cancellationToken).ConfigureAwait(false);
                            pendingDraft = new PendingDraftOperation
                            {
                                CreatorId = draftCreatorId,
                                OperationId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
                                AttemptedAt = DateTimeOffset.UtcNow,
                                Title = item.Draft.Title,
                                Body = body,
                                AssigneeIds = [.. assigneeIds],
                                ExistingItemIds = initialDraftIds,
                            };
                            log.PendingDrafts[key] = pendingDraft;
                            await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    itemId ??= await CreateItemAsync(
                        item,
                        target.ProjectId,
                        label,
                        warnings,
                        pendingDraft?.OperationId,
                        pendingDraft?.AssigneeIds,
                        log,
                        key,
                        logDirectory,
                        cancellationToken).ConfigureAwait(false);
                    if (itemId is null)
                    {
                        skipped++;
                        continue;
                    }

                    // Persist the mapping immediately so an interrupted run never duplicates this item.
                    log.Items[key] = itemId;
                    if (!log.ItemStates.TryGetValue(stateKey, out var itemState))
                    {
                        itemState = new ImportItemState
                        {
                            TargetItemId = itemId,
                            TargetContentIdentity = targetContentIdentity,
                        };
                        log.ItemStates[stateKey] = itemState;
                    }
                    log.PendingDrafts.Remove(key);
                    log.PendingContents.Remove(key);
                    await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);

                    using var targetItemScope = MigrationDiagnostics.ForItem(item, itemId,
                        item.Repository is { } sourceRepository ? RepositoryMapping.GetValueOrDefault(sourceRepository) : null, "replay-item-fields");
                    itemState.FieldValuesErrorContext = null;
                    itemState.FieldValueFailures = null;
                    if (ReapplyCompletedFieldValues && completedState is not null)
                    {
                        itemState.FieldValuesApplied = false;
                        itemState.FieldValuesError = null;
                        if (item.IsArchived)
                        {
                            if (await IsItemArchivedAsync(itemId, cancellationToken).ConfigureAwait(false))
                            {
                                OnProgress?.Invoke($"{prefix} {label}: temporarily unarchiving before reapplying field values.");
                                temporarilyUnarchived = true;
                                await UnarchiveItemAsync(
                                    target.ProjectId,
                                    itemId,
                                    cancellationToken).ConfigureAwait(false);
                            }

                            itemState.ArchiveApplied = false;
                            itemState.ArchiveError = null;
                            itemState.ArchiveErrorContext = null;
                        }

                        await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
                    }

                    itemState.FieldValuesApplied = await ApplyFieldValuesAsync(
                        item,
                        itemId,
                        target,
                        label,
                        warnings,
                        issueFields,
                        itemState,
                        snapshot.Fields,
                        cancellationToken).ConfigureAwait(false);
                    itemState.FieldValuesError = itemState.FieldValuesApplied
                        ? null
                        : "One or more field values could not be applied; resume will retry this stage.";
                    await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
                    if (temporarilyUnarchived)
                    {
                        await RestoreTemporaryArchiveAsync(
                            target.ProjectId,
                            itemState,
                            log,
                            logDirectory,
                            cancellationToken).ConfigureAwait(false);
                        temporarilyUnarchived = false;
                    }

                    if (completedState is null && !resumedPendingOperation)
                    {
                        created++;
                    }
                    else
                    {
                        resumed++;
                    }
                }
                catch (AmbiguousMutationResultException) when (!temporarilyUnarchived)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    MigrationDiagnostics.Attach(exception);
                    if (temporarilyUnarchived && completedState is not null)
                    {
                        try
                        {
                            await RestoreTemporaryArchiveAsync(
                                target.ProjectId,
                                completedState,
                                log,
                                logDirectory,
                                CancellationToken.None).ConfigureAwait(false);
                            temporarilyUnarchived = false;
                        }
                        catch (Exception restoreException)
                        {
                            completedState.FieldValuesError = MigrationDiagnostics.Failure(exception);
                            completedState.FieldValuesErrorContext = MigrationDiagnostics.Get(exception);
                            completedState.ArchiveApplied = false;
                            completedState.ArchiveError = MigrationDiagnostics.Failure(restoreException);
                            completedState.ArchiveErrorContext = MigrationDiagnostics.Get(restoreException);
                            var combined = new AggregateException(
                                $"{label}: field replay failed and the original archived state could not be restored.",
                                exception,
                                restoreException);
                            await ResumeStateStore.PersistFailureAsync(combined,
                                () => log.SaveAsync(logDirectory, CancellationToken.None)).ConfigureAwait(false);
                            throw combined;
                        }
                    }

                    if (!resumedPendingOperation
                        && (log.PendingDrafts.Remove(key) | log.PendingContents.Remove(key)))
                    {
                        await ResumeStateStore.PersistFailureAsync(exception,
                            () => log.SaveAsync(logDirectory, CancellationToken.None)).ConfigureAwait(false);
                    }
                    else if (log.ItemStates.TryGetValue(stateKey, out var itemState))
                    {
                        itemState.FieldValuesError = MigrationDiagnostics.Failure(exception);
                        itemState.FieldValuesErrorContext = MigrationDiagnostics.Get(exception);
                        await ResumeStateStore.PersistFailureAsync(exception,
                            () => log.SaveAsync(logDirectory, CancellationToken.None)).ConfigureAwait(false);
                    }

                    throw;
                }
            }
            catch (Exception exception) when (MigrationDiagnostics.Capture(exception))
            {
                throw;
            }
        }

        await ApplyPositionsAsync(items, target.ProjectId, log, logDirectory, cancellationToken).ConfigureAwait(false);
        await ArchiveItemsAsync(items, target.ProjectId, log, logDirectory, warnings, cancellationToken).ConfigureAwait(false);

        OnProgress?.Invoke(string.Create(CultureInfo.InvariantCulture,
            $"Item import finished: {created} created, {resumed} resumed, {alreadyComplete} already complete, {skipped} skipped, {warnings.Count} warnings."));

        return new ItemImportResult
        {
            Created = created,
            Resumed = resumed,
            AlreadyComplete = alreadyComplete,
            Skipped = skipped,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Builds the draft issue body with an attribution note (original creator and creation time)
    /// prepended, when the snapshot carries them. Returns the body unchanged otherwise.
    /// </summary>
    public static string? BuildDraftBody(DraftIssueSnapshot draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (draft.Creator is null && draft.CreatedAt is null)
        {
            return draft.Body;
        }

        var note = (draft.Creator, draft.CreatedAt) switch
        {
            (not null, not null) => $"> _Originally created by @{draft.Creator} on {draft.CreatedAt}._",
            (not null, null) => $"> _Originally created by @{draft.Creator}._",
            _ => $"> _Originally created on {draft.CreatedAt}._",
        };

        return string.IsNullOrEmpty(draft.Body) ? note : note + "\n\n" + draft.Body;
    }

    private async Task<string?> CreateItemAsync(
        ItemSnapshot item,
        string projectId,
        string label,
        List<string> warnings,
        string? clientMutationId,
        IReadOnlyList<string>? draftAssigneeIds,
        ImportLog log,
        string key,
        string logDirectory,
        CancellationToken cancellationToken)
    {
        switch (item.Type)
        {
            case "ISSUE" or "PULL_REQUEST":
                return await CreateContentItemAsync(
                    item,
                    projectId,
                    label,
                    warnings,
                    log,
                    key,
                    logDirectory,
                    cancellationToken).ConfigureAwait(false);

            case "DRAFT_ISSUE" when item.Draft is not null:
                return await CreateDraftItemAsync(item.Draft, projectId, draftAssigneeIds ?? [], clientMutationId, cancellationToken).ConfigureAwait(false);

            default:
                Warn(warnings, $"{label}: unsupported or incomplete item (type '{item.Type}'); skipping.");
                return null;
        }
    }

    private async Task<string?> CreateContentItemAsync(
        ItemSnapshot item,
        string projectId,
        string label,
        List<string> warnings,
        ImportLog log,
        string key,
        string logDirectory,
        CancellationToken cancellationToken)
    {
        var hasPendingOperation = log.PendingContents.TryGetValue(key, out var existingPending);
        if (item.Repository is null || item.Number is null)
        {
            if (hasPendingOperation)
            {
                throw new InvalidOperationException(
                    $"Pending content operation '{existingPending!.OperationId}' no longer has a repository and item number in the snapshot. Restore the original snapshot or reconcile the target manually.");
            }

            Warn(warnings, $"{label}: snapshot is missing the repository or number; skipping.");
            return null;
        }

        if (!RepositoryMapping.TryGetValue(item.Repository, out var targetRepository))
        {
            if (hasPendingOperation)
            {
                throw new InvalidOperationException(
                    $"Pending content operation '{existingPending!.OperationId}' can no longer resolve repository mapping for '{item.Repository}'. Restore the original mapping or reconcile the target manually.");
            }

            Warn(warnings, $"{label}: no repository mapping for '{item.Repository}'; skipping.");
            return null;
        }

        var separator = targetRepository.IndexOf('/', StringComparison.Ordinal);
        if (separator <= 0 || separator == targetRepository.Length - 1)
        {
            if (hasPendingOperation)
            {
                throw new InvalidOperationException(
                    $"Pending content operation '{existingPending!.OperationId}' has invalid repository mapping '{targetRepository}'. Restore the original mapping or reconcile the target manually.");
            }

            Warn(warnings, $"{label}: mapped repository '{targetRepository}' is not in 'owner/name' form; skipping.");
            return null;
        }

        var owner = targetRepository[..separator];
        var name = targetRepository[(separator + 1)..];
        var contentId = await ResolveIssueOrPullRequestIdAsync(owner, name, item.Number.Value, cancellationToken).ConfigureAwait(false);
        if (contentId is null)
        {
            if (hasPendingOperation)
            {
                throw new InvalidOperationException(
                    $"Pending content operation '{existingPending!.OperationId}' can no longer resolve '{targetRepository}#{item.Number.Value}'. Restore the original target content or reconcile the target manually.");
            }

            Warn(warnings, string.Create(CultureInfo.InvariantCulture,
                $"{label}: '{targetRepository}#{item.Number.Value}' was not found in the target; skipping."));
            return null;
        }

        PendingContentOperation pending;
        if (hasPendingOperation)
        {
            pending = existingPending!;
            if (!string.Equals(pending.ContentId, contentId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Pending content operation '{pending.OperationId}' no longer matches {label}. Restore the original snapshot or reconcile the target manually.");
            }

            return await ReconcilePendingContentAsync(
                projectId,
                pending,
                log.Items.Values,
                cancellationToken).ConfigureAwait(false);
        }

        var existingIds = await FindContentItemIdsAsync(projectId, contentId, cancellationToken).ConfigureAwait(false);
        pending = new PendingContentOperation
        {
            OperationId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            AttemptedAt = DateTimeOffset.UtcNow,
            ContentId = contentId,
            ExistingItemIds = [.. existingIds],
        };
        log.PendingContents[key] = pending;
        await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);

        var data = await _client.MutationAsync(
            "addProjectV2ItemById",
            """
            mutation($projectId: ID!, $contentId: ID!, $clientMutationId: String!) {
              addProjectV2ItemById(input: { projectId: $projectId, contentId: $contentId, clientMutationId: $clientMutationId }) {
                item { id }
              }
            }
            """,
            new { projectId, contentId },
            target: $"{projectId}/{contentId}",
            clientMutationId: pending.OperationId,
            requiredResultPath: "item.id",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return data.GetProperty("addProjectV2ItemById").GetProperty("item").GetProperty("id").GetString();
    }

    private async Task<string?> CreateDraftItemAsync(
        DraftIssueSnapshot draft,
        string projectId,
        IReadOnlyList<string> assigneeIds,
        string? clientMutationId,
        CancellationToken cancellationToken)
    {
        var data = await _client.MutationAsync(
            "addProjectV2DraftIssue",
            """
            mutation($projectId: ID!, $title: String!, $body: String, $assigneeIds: [ID!], $clientMutationId: String!) {
              addProjectV2DraftIssue(input: { projectId: $projectId, title: $title, body: $body, assigneeIds: $assigneeIds, clientMutationId: $clientMutationId }) {
                projectItem { id }
              }
            }
            """,
            new { projectId, title = draft.Title, body = BuildDraftBody(draft), assigneeIds },
            target: projectId,
            clientMutationId: clientMutationId,
            requiredResultPath: "projectItem.id",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return data.GetProperty("addProjectV2DraftIssue").GetProperty("projectItem").GetProperty("id").GetString();
    }

    private async Task<string> GetDraftCreatorIdAsync(CancellationToken cancellationToken)
    {
        var data = await _client.QueryAsync("query { viewer { id } }", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (data.TryGetProperty("viewer", out var viewer) && viewer.ValueKind == JsonValueKind.Object
            && viewer.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            && id.GetString() is { } viewerId && !string.IsNullOrWhiteSpace(viewerId))
        {
            return viewerId;
        }

        throw new GitHubGraphQLException("Cannot record the target viewer ID before creating a Draft Issue.");
    }

    private async Task<string[]> ReadDraftBaselineAsync(
        string projectId, IEnumerable<string> importedIds, CancellationToken cancellationToken)
    {
        var imported = importedIds.ToHashSet(StringComparer.Ordinal);
        var ids = new List<string>();
        await foreach (var node in _client.QueryPaginatedAsync(
            """
            query($projectId: ID!, $after: String) {
              node(id: $projectId) {
                ... on ProjectV2 {
                  items(first: 100, after: $after, archivedStates: [ARCHIVED, NOT_ARCHIVED]) {
                    nodes { id type }
                    pageInfo { hasNextPage endCursor }
                  }
                }
              }
            }
            """,
            new { projectId }, "node.items", cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (node.GetProperty("type").GetString() != "DRAFT_ISSUE")
            {
                continue;
            }

            var id = node.GetProperty("id").GetString();
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new GitHubGraphQLException("Missing Draft Issue item ID in the target baseline.");
            }

            if (!imported.Contains(id))
            {
                ids.Add(id);
            }
        }
        return ids.ToArray();
    }

    private async Task<List<(string Id, string? CreatorId)>> FindMatchingDraftsAsync(
        string projectId,
        PendingDraftOperation pending,
        CancellationToken cancellationToken)
    {
        var matches = new List<(string Id, string? CreatorId)>();
        await foreach (var node in _client.QueryPaginatedAsync(
            """
            query($projectId: ID!, $after: String) {
              node(id: $projectId) {
                ... on ProjectV2 {
                  items(first: 100, after: $after, archivedStates: [ARCHIVED, NOT_ARCHIVED]) {
                    nodes {
                      id
                      type
                      content { ... on DraftIssue { title body creator { ... on Node { id } } } }
                    }
                    pageInfo { hasNextPage endCursor }
                  }
                }
              }
            }
            """,
            new { projectId },
            "node.items",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var content = node.GetProperty("content");
            if (!string.Equals(node.GetProperty("type").GetString(), "DRAFT_ISSUE", StringComparison.Ordinal)
                || content.ValueKind != JsonValueKind.Object
                || !string.Equals(content.GetProperty("title").GetString(), pending.Title, StringComparison.Ordinal)
                || !string.Equals(
                    NormalizeDraftBody(content.GetProperty("body").GetString()),
                    NormalizeDraftBody(pending.Body),
                    StringComparison.Ordinal))
            {
                continue;
            }

            var id = node.GetProperty("id").GetString();
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new GitHubGraphQLException("Missing target Draft Issue item ID.");
            }

            var creatorId = content.TryGetProperty("creator", out var creator) && creator.ValueKind == JsonValueKind.Object
                && creator.TryGetProperty("id", out var actorId) ? actorId.GetString() : null;
            matches.Add((id, creatorId));
        }

        return matches;
    }

    private async Task<string> ReconcilePendingDraftAsync(
        string projectId,
        PendingDraftOperation pending,
        IEnumerable<string> importedIds,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var matches = await FindMatchingDraftsAsync(projectId, pending, cancellationToken).ConfigureAwait(false);
            var itemId = SelectReconciledDraftItemId(
                pending.OperationId,
                matches,
                pending.ExistingItemIds,
                importedIds,
                pending.CreatorId);
            if (itemId is not null)
            {
                return itemId;
            }

            if (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            $"Pending draft operation '{pending.OperationId}' is not visible in the target after reconciliation polling. Do not resend it until the target state has been reconciled manually.");
    }

    private async Task<IReadOnlyList<string>> FindContentItemIdsAsync(
        string projectId,
        string contentId,
        CancellationToken cancellationToken)
    {
        if (_useContentMembership)
        {
            try
            {
                return await FindContentMembershipIdsAsync(projectId, contentId, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubGraphQLException exception) when (IsUnsupportedContentMembership(exception))
            {
                _useContentMembership = false;
                OnProgress?.Invoke("This host does not support archived content membership lookup; using full target Item scans.");
            }
        }

        return await FindContentItemIdsByProjectAsync(projectId, contentId, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsUnsupportedContentMembership(GitHubGraphQLException exception)
    {
        if (exception.ErrorsJson is null) return false;
        try
        {
            using var document = JsonDocument.Parse(exception.ErrorsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0) return false;
            return document.RootElement.EnumerateArray().All(error =>
            {
                if (error.ValueKind != JsonValueKind.Object
                    || !error.TryGetProperty("extensions", out var extensions)
                    || extensions.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                var code = GraphQLDiagnosticSanitizer.GetString(extensions, "code");
                var type = GraphQLDiagnosticSanitizer.GetString(extensions, "typeName");
                var field = GraphQLDiagnosticSanitizer.GetString(extensions, "fieldName");
                return (code == "undefinedField" && type is "Issue" or "PullRequest" && field == "projectItems")
                    || (code == "argumentNotAccepted"
                        && GraphQLDiagnosticSanitizer.GetString(extensions, "name") == "projectItems"
                        && GraphQLDiagnosticSanitizer.GetString(extensions, "argumentName") == "includeArchived");
            });
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<string>> FindContentMembershipIdsAsync(
        string projectId,
        string contentId,
        CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        // A fresh content-scoped baseline observes external changes without enumerating
        // every target item. Keep archived memberships for pending-operation recovery.
        await foreach (var node in _client.QueryPaginatedAsync(
            """
            query($contentId: ID!, $after: String) {
              node(id: $contentId) {
                ... on Issue {
                  projectItems(first: 100, after: $after, includeArchived: true) {
                    nodes {
                      id
                      project { id }
                    }
                    pageInfo { hasNextPage endCursor }
                  }
                }
                ... on PullRequest {
                  projectItems(first: 100, after: $after, includeArchived: true) {
                    nodes { id project { id } }
                    pageInfo { hasNextPage endCursor }
                  }
                }
              }
            }
            """,
            new { contentId },
            "node.projectItems",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(node.GetProperty("project").GetProperty("id").GetString(), projectId, StringComparison.Ordinal)
                && node.GetProperty("id").GetString() is { } id)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private async Task<IReadOnlyList<string>> FindContentItemIdsByProjectAsync(
        string projectId,
        string contentId,
        CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        await foreach (var node in _client.QueryPaginatedAsync(
            """
            query($projectId: ID!, $after: String) {
              node(id: $projectId) {
                ... on ProjectV2 {
                  items(first: 100, after: $after, archivedStates: [ARCHIVED, NOT_ARCHIVED]) {
                    nodes {
                      id
                      content {
                        ... on Issue { id }
                        ... on PullRequest { id }
                      }
                    }
                    pageInfo { hasNextPage endCursor }
                  }
                }
              }
            }
            """,
            new { projectId },
            "node.items",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var content = node.GetProperty("content");
            if (content.ValueKind == JsonValueKind.Object
                && content.TryGetProperty("id", out var targetContentId)
                && string.Equals(targetContentId.GetString(), contentId, StringComparison.Ordinal)
                && node.GetProperty("id").GetString() is { } id)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private async Task<string> ReconcilePendingContentAsync(
        string projectId,
        PendingContentOperation pending,
        IEnumerable<string> importedIds,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var matchingIds = await FindContentItemIdsAsync(projectId, pending.ContentId, cancellationToken).ConfigureAwait(false);
            var excluded = new HashSet<string>(pending.ExistingItemIds, StringComparer.Ordinal);
            excluded.UnionWith(importedIds);
            var candidates = matchingIds.Where(id => !excluded.Contains(id)).Distinct(StringComparer.Ordinal).ToArray();
            if (candidates.Length == 1)
            {
                return candidates[0];
            }

            if (candidates.Length > 1)
            {
                throw new InvalidOperationException(
                    $"Pending content operation '{pending.OperationId}' matches multiple new target items. Reconcile the target manually before resuming.");
            }

            if (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            $"Pending content operation '{pending.OperationId}' is not visible in the target after reconciliation polling. Do not resend it until the target state has been reconciled manually.");
    }

    internal static string? SelectReconciledDraftItemId(
        string operationId,
        IEnumerable<(string Id, string? CreatorId)> matches,
        IEnumerable<string> existingIds,
        IEnumerable<string> importedIds,
        string? expectedCreatorId)
    {
        var excluded = new HashSet<string>(existingIds, StringComparer.Ordinal);
        excluded.UnionWith(importedIds);
        string? candidate = null;
        foreach (var (id, creatorId) in matches)
        {
            if (excluded.Contains(id))
            {
                continue;
            }

            if (expectedCreatorId is not null)
            {
                if (string.IsNullOrWhiteSpace(creatorId))
                {
                    throw new InvalidOperationException(
                        $"Cannot verify the creator for pending draft operation '{operationId}'. Reconcile the target manually.");
                }

                if (creatorId != expectedCreatorId)
                {
                    continue;
                }
            }

            if (candidate is not null && candidate != id)
            {
                throw new InvalidOperationException(
                    $"Pending draft operation '{operationId}' matches multiple new target items. Reconcile the target manually before resuming.");
            }

            candidate = id;
        }

        return candidate;
    }

    private static string NormalizeDraftBody(string? body) => body ?? string.Empty;

    private async Task<string[]> ResolveAssigneeIdsAsync(DraftIssueSnapshot draft, List<string> warnings, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        foreach (var login in draft.Assignees)
        {
            if (!UserMapping.TryGetValue(login, out var targetLogin))
            {
                Warn(warnings, $"draft '{draft.Title}': no user mapping for assignee '{login}'; dropping.");
                continue;
            }

            var userId = await GetUserIdAsync(targetLogin, cancellationToken).ConfigureAwait(false);
            if (userId is null)
            {
                Warn(warnings, $"draft '{draft.Title}': mapped assignee '{targetLogin}' was not found; dropping.");
                continue;
            }

            ids.Add(userId);
        }

        return [.. ids];
    }

    private async Task<bool> ApplyFieldValuesAsync(
        ItemSnapshot item,
        string itemId,
        ImportResult target,
        string label,
        List<string> warnings,
        Dictionary<string, FieldSnapshot> issueFields,
        ImportItemState state,
        IReadOnlyList<FieldSnapshot> fields,
        CancellationToken cancellationToken)
    {
        var allApplied = await ApplyIssueFieldValuesAsync(
            item,
            target,
            label,
            warnings,
            issueFields,
            state,
            cancellationToken).ConfigureAwait(false);
        foreach (var value in item.FieldValues)
        {
            using var fieldScope = MigrationDiagnostics.ForElement(new()
            {
                Kind = "Field",
                Name = value.FieldName,
                DataType = fields.FirstOrDefault(field => string.Equals(field.Name, value.FieldName, StringComparison.Ordinal))?.DataType,
                TargetId = target.FieldIds.GetValueOrDefault(value.FieldName),
            }, "updateProjectV2ItemFieldValue");
            if (string.Equals(value.FieldName, TitleFieldName, StringComparison.Ordinal))
            {
                continue; // Set through item content.
            }

            if (IsIssueFieldValue(value, issueFields))
            {
                continue;
            }

            if (!target.FieldIds.TryGetValue(value.FieldName, out var fieldId))
            {
                Warn(warnings, $"{label}: field '{value.FieldName}' does not exist in the target project; skipping the value.", state);
                allApplied = false;
                continue;
            }

            object? valueInput;
            if (value.Text is not null)
            {
                valueInput = new { text = value.Text };
            }
            else if (value.Number is { } number)
            {
                valueInput = new { number };
            }
            else if (value.Date is not null)
            {
                valueInput = new { date = value.Date };
            }
            else if (value.SingleSelectOptionName is not null)
            {
                if (!target.OptionIds.TryGetValue(value.FieldName, out var options)
                    || !options.TryGetValue(value.SingleSelectOptionName, out var optionId))
                {
                    Warn(warnings, $"{label}: an option of field '{value.FieldName}' has no target id; skipping the value.", state);
                    allApplied = false;
                    continue;
                }

                valueInput = new { singleSelectOptionId = optionId };
            }
            else if (value.MultiSelectOptionNames is not null)
            {
                target.OptionIds.TryGetValue(value.FieldName, out var options);
                if (!TryResolveOptionIds(
                        value.MultiSelectOptionNames,
                        options,
                        out var optionIds,
                        out var missingOptions))
                {
                    var warning = $"{label}: field '{value.FieldName}' has missing target option ids; skipping the value.";
                    Warn(warnings, warning, state);
                    allApplied = false;
                    continue;
                }

                valueInput = new { multiSelectOptionIds = optionIds };
            }
            else if (value.IterationTitle is not null)
            {
                if (!target.IterationIds.TryGetValue(value.FieldName, out var iterations)
                    || !iterations.TryGetValue(value.IterationTitle, out var iterationId))
                {
                    Warn(warnings, $"{label}: an iteration of field '{value.FieldName}' has no target id; skipping the value.", state);
                    allApplied = false;
                    continue;
                }

                valueInput = new { iterationId };
            }
            else
            {
                continue; // Empty value: nothing to set.
            }

            await _client.MutationAsync(
                "updateProjectV2ItemFieldValue",
                """
                mutation($projectId: ID!, $itemId: ID!, $fieldId: ID!, $value: ProjectV2FieldValue!, $clientMutationId: String!) {
                  updateProjectV2ItemFieldValue(input: { projectId: $projectId, itemId: $itemId, fieldId: $fieldId, value: $value, clientMutationId: $clientMutationId }) {
                    projectV2Item { id }
                  }
                }
                """,
                new { projectId = target.ProjectId, itemId, fieldId, value = valueInput },
                MutationRetryPolicy.Idempotent,
                target: itemId,
                requiredResultPath: "projectV2Item.id",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return allApplied;
    }

    private async Task<bool> ApplyIssueFieldValuesAsync(
        ItemSnapshot item,
        ImportResult target,
        string label,
        List<string> warnings,
        Dictionary<string, FieldSnapshot> issueFields,
        ImportItemState state,
        CancellationToken cancellationToken)
    {
        if (issueFields.Count == 0)
        {
            return true;
        }

        var sourceValues = item.FieldValues
            .Where(value => IsIssueFieldValue(value, issueFields))
            .ToDictionary(value => value.FieldName, StringComparer.Ordinal);
        if (item.Type != "ISSUE")
        {
            foreach (var value in sourceValues.Values)
            {
                using var fieldScope = MigrationDiagnostics.ForElement(new()
                {
                    Kind = "IssueField",
                    Name = value.FieldName,
                }, "prepare-issue-field");
                Warn(warnings, $"{label}: Issue Field '{value.FieldName}' can only be applied to issues; skipping the value.", state);
            }

            return sourceValues.Count == 0;
        }

        var targetIssueId = await ResolveTargetIssueIdAsync(item, cancellationToken).ConfigureAwait(false);
        if (targetIssueId is null)
        {
            Warn(warnings, $"{label}: target issue could not be resolved; skipping Issue Field values.", state);
            return false;
        }

        var allApplied = true;
        var issueValueInputs = new List<object>();
        foreach (var field in issueFields.Values)
        {
            using var fieldScope = MigrationDiagnostics.ForElement(new()
            {
                Kind = "IssueField",
                Name = field.Name,
                DataType = field.DataType,
                TargetId = target.IssueFieldIds.GetValueOrDefault(field.Name),
            }, "prepare-issue-field");
            if (!target.IssueFieldIds.TryGetValue(field.Name, out var issueFieldId))
            {
                Warn(warnings, $"{label}: Issue Field '{field.Name}' was not created or mapped in the target organization; skipping the value.", state);
                allApplied = false;
                continue;
            }

            object? issueValueInput;
            if (sourceValues.TryGetValue(field.Name, out var sourceValue))
            {
                issueValueInput = BuildIssueFieldValueInput(sourceValue, issueFieldId, target, label, warnings, state);
                if (issueValueInput is null)
                {
                    allApplied = false;
                    continue;
                }
            }
            else
            {
                issueValueInput = new { fieldId = issueFieldId, delete = true };
            }

            issueValueInputs.Add(issueValueInput);
        }

        if (issueValueInputs.Count > 0)
        {
            using var batchScope = MigrationDiagnostics.ForElement(new() { Kind = "IssueFieldBatch" }, "setIssueFieldValue");
            await _client.MutationAsync(
                "setIssueFieldValue",
                """
                mutation($issueId: ID!, $issueFields: [IssueFieldCreateOrUpdateInput!]!, $clientMutationId: String!) {
                  setIssueFieldValue(input: { issueId: $issueId, issueFields: $issueFields, clientMutationId: $clientMutationId }) {
                    issue { id }
                  }
                }
                """,
                new { issueId = targetIssueId, issueFields = issueValueInputs },
                MutationRetryPolicy.Idempotent,
                target: targetIssueId,
                requiredResultPath: "issue.id",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return allApplied;
    }

    internal static bool IsIssueFieldValue(
        FieldValueSnapshot value,
        Dictionary<string, FieldSnapshot> issueFields) =>
        value.IsIssueField == true
        || (value.IsIssueField is null
            && issueFields.ContainsKey(value.FieldName));

    private object? BuildIssueFieldValueInput(
        FieldValueSnapshot value,
        string issueFieldId,
        ImportResult target,
        string label,
        List<string> warnings,
        ImportItemState state)
    {
        if (value.Text is not null)
        {
            return new { fieldId = issueFieldId, textValue = value.Text };
        }

        if (value.Number is { } number)
        {
            return new { fieldId = issueFieldId, numberValue = number };
        }

        if (value.Date is not null)
        {
            return new { fieldId = issueFieldId, dateValue = value.Date };
        }

        if (value.SingleSelectOptionName is not null)
        {
            target.IssueFieldOptionIds.TryGetValue(value.FieldName, out var targetOptions);
            if (!TryResolveOptionIds(
                    [value.SingleSelectOptionName],
                    targetOptions,
                    out var optionIds,
                    out var missing))
            {
                Warn(warnings, $"{label}: an option of Issue Field '{value.FieldName}' has no target id; skipping the value.", state);
                return null;
            }

            return new { fieldId = issueFieldId, singleSelectOptionId = optionIds[0] };
        }

        if (value.MultiSelectOptionNames is not null)
        {
            target.IssueFieldOptionIds.TryGetValue(value.FieldName, out var targetOptions);
            if (!TryResolveOptionIds(
                    value.MultiSelectOptionNames,
                    targetOptions,
                    out var optionIds,
                    out var missing))
            {
                Warn(warnings, $"{label}: options of Issue Field '{value.FieldName}' have missing target ids; skipping the value.", state);
                return null;
            }

            return new { fieldId = issueFieldId, multiSelectOptionIds = optionIds };
        }

        Warn(warnings, $"{label}: Issue Field '{value.FieldName}' has no supported value; skipping.", state);
        return null;
    }

    private static bool TryResolveOptionIds(
        IReadOnlyList<string> optionNames,
        IReadOnlyDictionary<string, string>? targetOptions,
        out string[] optionIds,
        out string[] missing)
    {
        var ids = new List<string>(optionNames.Count);
        var missingNames = new List<string>();
        if (targetOptions is null)
        {
            missingNames.AddRange(optionNames);
        }
        else
        {
            foreach (var optionName in optionNames)
            {
                if (targetOptions.TryGetValue(optionName, out var optionId))
                {
                    ids.Add(optionId);
                }
                else
                {
                    missingNames.Add(optionName);
                }
            }
        }

        optionIds = [.. ids];
        missing = [.. missingNames];
        return targetOptions is not null && missing.Length == 0;
    }

    private async Task<string?> ResolveTargetIssueIdAsync(ItemSnapshot item, CancellationToken cancellationToken)
    {
        if (item.Repository is null
            || item.Number is null
            || !RepositoryMapping.TryGetValue(item.Repository, out var targetRepository))
        {
            return null;
        }

        var separator = targetRepository.IndexOf('/', StringComparison.Ordinal);
        if (separator <= 0 || separator == targetRepository.Length - 1)
        {
            return null;
        }

        return await ResolveIssueOrPullRequestIdAsync(
            targetRepository[..separator],
            targetRepository[(separator + 1)..],
            item.Number.Value,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores snapshot order by chaining updateProjectV2ItemPosition (afterId = previous item's new id). Archived items are excluded.</summary>
    private async Task ApplyPositionsAsync(
        List<ItemSnapshot> items,
        string projectId,
        ImportLog log,
        string logDirectory,
        CancellationToken cancellationToken)
    {
        OnProgress?.Invoke("Applying item positions...");
        string? afterId = null;
        foreach (var item in items)
        {
            var stateKey = BuildItemStateKey(item);
            if (!log.ItemStates.TryGetValue(stateKey, out var state))
            {
                continue;
            }

            var itemId = state.TargetItemId;
            using var itemScope = MigrationDiagnostics.ForItem(item, itemId,
                item.Repository is { } repository ? RepositoryMapping.GetValueOrDefault(repository) : null, "updateProjectV2ItemPosition");
            if (!item.IsArchived && !state.PositionApplied)
            {
                try
                {
                    await _client.MutationAsync(
                        "updateProjectV2ItemPosition",
                        """
                        mutation($projectId: ID!, $itemId: ID!, $afterId: ID, $clientMutationId: String!) {
                          updateProjectV2ItemPosition(input: { projectId: $projectId, itemId: $itemId, afterId: $afterId, clientMutationId: $clientMutationId }) {
                            clientMutationId
                          }
                        }
                        """,
                        new { projectId, itemId, afterId },
                        MutationRetryPolicy.Idempotent,
                        target: itemId,
                        requiredResultPath: "clientMutationId",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    state.PositionApplied = true;
                    state.PositionError = null;
                    state.PositionErrorContext = null;
                    await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    state.PositionError = MigrationDiagnostics.Failure(exception);
                    state.PositionErrorContext = MigrationDiagnostics.Get(exception);
                    await ResumeStateStore.PersistFailureAsync(exception,
                        () => log.SaveAsync(logDirectory, CancellationToken.None)).ConfigureAwait(false);
                    throw;
                }
            }
            else if (item.IsArchived && !state.PositionApplied)
            {
                state.PositionApplied = true;
                await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
            }

            if (!item.IsArchived)
            {
                afterId = itemId;
            }
        }
    }

    private async Task ArchiveItemsAsync(
        List<ItemSnapshot> items,
        string projectId,
        ImportLog log,
        string logDirectory,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            var stateKey = BuildItemStateKey(item);
            if (!log.ItemStates.TryGetValue(stateKey, out var state)
                || state.ArchiveApplied
                || !state.FieldValuesApplied
                || !state.PositionApplied)
            {
                continue;
            }

            if (!item.IsArchived)
            {
                state.ArchiveApplied = true;
                state.ArchiveError = null;
                state.ArchiveErrorContext = null;
                await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using var itemScope = MigrationDiagnostics.ForItem(item, state.TargetItemId,
                item.Repository is { } repository ? RepositoryMapping.GetValueOrDefault(repository) : null, "archiveProjectV2Item");
            try
            {
                await _client.MutationAsync(
                    "archiveProjectV2Item",
                    ArchiveItemMutation,
                    new { projectId, itemId = state.TargetItemId },
                    MutationRetryPolicy.Idempotent,
                    target: state.TargetItemId,
                    requiredResultPath: "item.id",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                state.ArchiveApplied = true;
                state.ArchiveError = null;
                state.ArchiveErrorContext = null;
                await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubGraphQLException exception)
            {
                if (await IsItemArchivedAsync(state.TargetItemId, cancellationToken).ConfigureAwait(false))
                {
                    state.ArchiveApplied = true;
                    state.ArchiveError = null;
                    state.ArchiveErrorContext = null;
                    await log.SaveAsync(logDirectory, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                state.ArchiveError = MigrationDiagnostics.Failure(exception);
                state.ArchiveErrorContext = MigrationDiagnostics.Get(exception);
                await ResumeStateStore.PersistFailureAsync(exception,
                    () => log.SaveAsync(logDirectory, CancellationToken.None)).ConfigureAwait(false);
                Warn(warnings, $"{DescribeItem(item)}: could not archive: {MigrationDiagnostics.Failure(exception)}");
            }
        }
    }

    private async Task<bool> IsItemArchivedAsync(string itemId, CancellationToken cancellationToken)
    {
        var data = await _client.QueryAsync(
            """
            query($itemId: ID!) {
              node(id: $itemId) {
                ... on ProjectV2Item { isArchived }
              }
            }
            """,
            new { itemId },
            cancellationToken).ConfigureAwait(false);
        var node = data.GetProperty("node");
        return node.ValueKind == JsonValueKind.Object
            && node.TryGetProperty("isArchived", out var archived)
            && archived.GetBoolean();
    }

    private async Task UnarchiveItemAsync(
        string projectId,
        string itemId,
        CancellationToken cancellationToken)
    {
        await _client.MutationAsync(
            "unarchiveProjectV2Item",
            """
            mutation($projectId: ID!, $itemId: ID!, $clientMutationId: String!) {
              unarchiveProjectV2Item(input: { projectId: $projectId, itemId: $itemId, clientMutationId: $clientMutationId }) {
                item { id }
              }
            }
            """,
            new { projectId, itemId },
            MutationRetryPolicy.Idempotent,
            target: itemId,
            requiredResultPath: "item.id",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreTemporaryArchiveAsync(
        string projectId,
        ImportItemState state,
        ImportLog log,
        string logDirectory,
        CancellationToken cancellationToken)
    {
        var identity = MigrationDiagnostics.Current?.Item is { } item
            ? item with { TargetId = state.TargetItemId }
            : new MigrationElementIdentity { Kind = "Item", TargetId = state.TargetItemId };
        using var restoreScope = MigrationDiagnostics.Begin((MigrationDiagnostics.Current ?? new()) with
        {
            Element = identity,
            Item = identity,
            Stage = "restoring-item-archive",
            Operation = "archiveProjectV2Item",
        });
        try
        {
            await _client.MutationAsync(
                "archiveProjectV2Item",
                ArchiveItemMutation,
                new { projectId, itemId = state.TargetItemId },
                MutationRetryPolicy.Idempotent,
                target: state.TargetItemId,
                requiredResultPath: "item.id",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is GitHubGraphQLException or AmbiguousMutationResultException)
        {
            if (!await IsItemArchivedAsync(state.TargetItemId, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }

        state.ArchiveApplied = true;
        state.ArchiveError = null;
        state.ArchiveErrorContext = null;
        await log.SaveAsync(logDirectory, cancellationToken).ConfigureAwait(false);
    }

    private const string ArchiveItemMutation =
        """
        mutation($projectId: ID!, $itemId: ID!, $clientMutationId: String!) {
          archiveProjectV2Item(input: { projectId: $projectId, itemId: $itemId, clientMutationId: $clientMutationId }) {
            item { id }
          }
        }
        """;

    private static string BuildItemStateKey(ItemSnapshot item)
    {
        var identity = item.Type switch
        {
            "DRAFT_ISSUE" when item.Draft is not null
                => $"{item.Type}:{item.Draft.Title}:{item.Draft.Body}:{item.Draft.Creator}:{item.Draft.CreatedAt}",
            _ when item.Repository is not null && item.Number is not null
                => string.Create(CultureInfo.InvariantCulture, $"{item.Type}:{item.Repository}:{item.Number.Value}"),
            _ => item.Type,
        };
        return string.Create(CultureInfo.InvariantCulture, $"{identity}:position:{item.Position}");
    }

    private string? GetTargetContentIdentity(ItemSnapshot item, IReadOnlyList<string>? draftAssigneeIds)
    {
        if (item.Type == "DRAFT_ISSUE")
        {
            return "DRAFT_ISSUE:assignees:" + string.Join(",", draftAssigneeIds ?? []);
        }

        if (item.Type is not ("ISSUE" or "PULL_REQUEST")
            || item.Repository is null
            || item.Number is null)
        {
            return null;
        }

        var repository = RepositoryMapping.TryGetValue(item.Repository, out var mappedRepository)
            ? mappedRepository
            : null;
        return repository is null
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"{item.Type}:{repository.ToLowerInvariant()}:{item.Number.Value}");
    }

    private async Task<string?> ResolveIssueOrPullRequestIdAsync(string owner, string name, int number, CancellationToken cancellationToken)
    {
        try
        {
            var data = await _client.QueryAsync(
                """
                query($owner: String!, $name: String!, $number: Int!) {
                  repository(owner: $owner, name: $name) {
                    issueOrPullRequest(number: $number) {
                      ... on Issue { id }
                      ... on PullRequest { id }
                    }
                  }
                }
                """,
                new { owner, name, number },
                cancellationToken).ConfigureAwait(false);

            var repository = data.GetProperty("repository");
            if (repository.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var content = repository.GetProperty("issueOrPullRequest");
            return content.ValueKind == JsonValueKind.Object ? content.GetProperty("id").GetString() : null;
        }
        catch (GitHubGraphQLException exception) when (exception.ErrorType == "NOT_FOUND")
        {
            return null;
        }
    }

    private async Task<string?> GetUserIdAsync(string login, CancellationToken cancellationToken)
    {
        if (_userIdCache.TryGetValue(login, out var cached))
        {
            return cached;
        }

        string? id;
        try
        {
            var data = await _client.QueryAsync(
                "query($login: String!) { user(login: $login) { id } }",
                new { login },
                cancellationToken).ConfigureAwait(false);

            var user = data.GetProperty("user");
            id = user.ValueKind == JsonValueKind.Object ? user.GetProperty("id").GetString() : null;
        }
        catch (GitHubGraphQLException exception) when (exception.ErrorType == "NOT_FOUND")
        {
            id = null;
        }

        _userIdCache[login] = id;
        return id;
    }

    private void Warn(List<string> warnings, string message, ImportItemState? state = null)
    {
        if (state is not null && MigrationDiagnostics.Current is { } context)
        {
            (state.FieldValueFailures ??= []).Add(context);
        }
        message = MigrationDiagnostics.Warning(message);
        warnings.Add(message);
        OnProgress?.Invoke("warning: " + message);
    }

    private static string DescribeItem(ItemSnapshot item) => item.Type switch
    {
        "DRAFT_ISSUE" => $"draft '{item.Draft?.Title}'",
        _ when item.Repository is not null && item.Number is not null
            => string.Create(CultureInfo.InvariantCulture, $"{item.Type} {item.Repository}#{item.Number.Value}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"item at position {item.Position}"),
    };
}
