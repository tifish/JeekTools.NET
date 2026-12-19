namespace JeekTools.Sync;

/// <summary>Baseline entry recorded on a sync client for 3-way comparison.</summary>
public sealed record SyncBaselineRecord(
    string RelativePath,
    long Size,
    long LocalLastModifiedMs,
    long RemoteLastModifiedMs,
    long LocalEditedAtMs = 0,
    long RemoteEditedAtMs = 0);

/// <summary>Planned sync action produced by <see cref="SyncPlanner"/>.</summary>
public abstract record SyncPlanAction(string RelativePath)
{
    public sealed record RecordBaselineOnly(string RelativePath, long Size, long LocalLastModifiedMs, long RemoteLastModifiedMs)
        : SyncPlanAction(RelativePath);

    public sealed record PruneBaseline(string RelativePath)
        : SyncPlanAction(RelativePath);

    public sealed record Upload(SyncedFileInfo Local, bool Overwrite)
        : SyncPlanAction(Local.RelativePath);

    public sealed record Download(SyncedFileInfo Remote, SyncedFileInfo? ReplaceExisting)
        : SyncPlanAction(Remote.RelativePath);

    public sealed record DeleteRemote(SyncedFileInfo Remote)
        : SyncPlanAction(Remote.RelativePath);

    public sealed record DeleteLocal(SyncedFileInfo Local)
        : SyncPlanAction(Local.RelativePath);

    public sealed record RenameRemote(SyncedFileInfo FromRemote, SyncedFileInfo ToLocal)
        : SyncPlanAction(ToLocal.RelativePath);

    public sealed record RenameLocal(SyncedFileInfo FromLocal, SyncedFileInfo ToRemote)
        : SyncPlanAction(ToRemote.RelativePath);

    public sealed record ResolveConflict(SyncedFileInfo Local, SyncedFileInfo Remote)
        : SyncPlanAction(Local.RelativePath);
}

/// <summary>
/// Pure 3-way sync planner usable by any .NET client (e.g. JeekMusic or PC sync agents).
/// Supports <see cref="SyncDirection.SendReceive"/>, <see cref="SyncDirection.SendOnly"/>,
/// <see cref="SyncDirection.ReceiveOnly"/>, and optional rename folding when fingerprints match.
/// </summary>
public static class SyncPlanner
{
    public static List<SyncPlanAction> Plan(
        IReadOnlyList<SyncedFileInfo> localFiles,
        IReadOnlyList<SyncedFileInfo> remoteFiles,
        IReadOnlyDictionary<string, SyncBaselineRecord> baseline,
        SyncDirection direction = SyncDirection.SendReceive,
        long toleranceMs = SyncFingerprint.DefaultTimestampToleranceMs,
        bool preferEditedAtWhenSameMtime = false)
    {
        var localMap = new Dictionary<string, SyncedFileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in localFiles)
            localMap[item.RelativePath] = item;

        var remoteMap = new Dictionary<string, SyncedFileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in remoteFiles)
            remoteMap[item.RelativePath] = item;

        var baseMap = new Dictionary<string, SyncBaselineRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in baseline.Values)
            baseMap[entry.RelativePath] = entry;

        var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        allKeys.UnionWith(localMap.Keys);
        allKeys.UnionWith(remoteMap.Keys);
        allKeys.UnionWith(baseMap.Keys);

        var actions = new List<SyncPlanAction>();
        foreach (var key in allKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            localMap.TryGetValue(key, out var local);
            remoteMap.TryGetValue(key, out var remote);
            baseMap.TryGetValue(key, out var baseEntry);

            if (local is null && remote is null)
            {
                if (baseEntry is not null)
                    actions.Add(new SyncPlanAction.PruneBaseline(baseEntry.RelativePath));
                continue;
            }

            if (local is not null && remote is null)
            {
                switch (direction)
                {
                    case SyncDirection.SendOnly:
                        actions.Add(new SyncPlanAction.Upload(local, Overwrite: false));
                        break;

                    case SyncDirection.ReceiveOnly:
                        if (baseEntry is not null
                            && SyncFingerprint.MatchesMeta(local.Size, local.LastModifiedMs, baseEntry.Size, baseEntry.LocalLastModifiedMs, toleranceMs))
                        {
                            actions.Add(new SyncPlanAction.DeleteLocal(local));
                        }
                        break;

                    case SyncDirection.SendReceive:
                    default:
                        if (baseEntry is null)
                            actions.Add(new SyncPlanAction.Upload(local, Overwrite: false));
                        else if (SyncFingerprint.MatchesMeta(local.Size, local.LastModifiedMs, baseEntry.Size, baseEntry.LocalLastModifiedMs, toleranceMs))
                            actions.Add(new SyncPlanAction.DeleteLocal(local));
                        else
                            actions.Add(new SyncPlanAction.Upload(local, Overwrite: true));
                        break;
                }
                continue;
            }

            if (local is null && remote is not null)
            {
                switch (direction)
                {
                    case SyncDirection.SendOnly:
                        if (baseEntry is not null)
                            actions.Add(new SyncPlanAction.PruneBaseline(baseEntry.RelativePath));
                        break;

                    case SyncDirection.ReceiveOnly:
                        actions.Add(new SyncPlanAction.Download(remote, ReplaceExisting: null));
                        break;

                    case SyncDirection.SendReceive:
                    default:
                        if (baseEntry is null)
                            actions.Add(new SyncPlanAction.Download(remote, ReplaceExisting: null));
                        else if (SyncFingerprint.MatchesMeta(remote.Size, remote.LastModifiedMs, baseEntry.Size, baseEntry.RemoteLastModifiedMs, toleranceMs))
                            actions.Add(new SyncPlanAction.DeleteRemote(remote));
                        else
                            actions.Add(new SyncPlanAction.Download(remote, ReplaceExisting: null));
                        break;
                }
                continue;
            }

            // Both sides exist.
            if (SyncFingerprint.MatchesMeta(local!.Size, local.LastModifiedMs, remote!.Size, remote.LastModifiedMs, toleranceMs))
            {
                var needsBaseline = baseEntry is null
                                    || !SyncFingerprint.MatchesMeta(baseEntry.Size, baseEntry.LocalLastModifiedMs, local.Size, local.LastModifiedMs, toleranceMs)
                                    || !SyncFingerprint.MatchesMeta(baseEntry.Size, baseEntry.RemoteLastModifiedMs, remote.Size, remote.LastModifiedMs, toleranceMs);
                if (needsBaseline)
                    actions.Add(new SyncPlanAction.RecordBaselineOnly(remote.RelativePath, local.Size, local.LastModifiedMs, remote.LastModifiedMs));
                continue;
            }

            if (direction == SyncDirection.SendOnly)
            {
                if (baseEntry is null || !SyncFingerprint.MatchesMeta(local.Size, local.LastModifiedMs, baseEntry.Size, baseEntry.LocalLastModifiedMs, toleranceMs))
                    actions.Add(new SyncPlanAction.Upload(local, Overwrite: true));
                continue;
            }

            if (direction == SyncDirection.ReceiveOnly)
            {
                if (baseEntry is null || !SyncFingerprint.MatchesMeta(remote.Size, remote.LastModifiedMs, baseEntry.Size, baseEntry.RemoteLastModifiedMs, toleranceMs))
                    actions.Add(new SyncPlanAction.Download(remote, ReplaceExisting: local));
                continue;
            }

            // SendReceive conflict/update resolution.
            if (baseEntry is null)
            {
                if (preferEditedAtWhenSameMtime
                    && Math.Abs(local.LastModifiedMs - remote.LastModifiedMs) <= toleranceMs
                    && local.Size != remote.Size
                    && local.EditedAtMs != remote.EditedAtMs)
                {
                    if (local.EditedAtMs > remote.EditedAtMs)
                        actions.Add(new SyncPlanAction.Upload(local, Overwrite: true));
                    else
                        actions.Add(new SyncPlanAction.Download(remote, ReplaceExisting: local));
                }
                else
                {
                    actions.Add(new SyncPlanAction.ResolveConflict(local, remote));
                }
            }
            else
            {
                var localUnchanged = SyncFingerprint.MatchesMeta(local.Size, local.LastModifiedMs, baseEntry.Size, baseEntry.LocalLastModifiedMs, toleranceMs);
                var remoteUnchanged = SyncFingerprint.MatchesMeta(remote.Size, remote.LastModifiedMs, baseEntry.Size, baseEntry.RemoteLastModifiedMs, toleranceMs);
                if (localUnchanged && !remoteUnchanged)
                    actions.Add(new SyncPlanAction.Download(remote, ReplaceExisting: local));
                else if (!localUnchanged && remoteUnchanged)
                    actions.Add(new SyncPlanAction.Upload(local, Overwrite: true));
                else if (!localUnchanged && !remoteUnchanged)
                {
                    if (preferEditedAtWhenSameMtime
                        && Math.Abs(local.LastModifiedMs - remote.LastModifiedMs) <= toleranceMs
                        && local.Size != remote.Size
                        && local.EditedAtMs != remote.EditedAtMs)
                    {
                        if (local.EditedAtMs > remote.EditedAtMs)
                            actions.Add(new SyncPlanAction.Upload(local, Overwrite: true));
                        else
                            actions.Add(new SyncPlanAction.Download(remote, ReplaceExisting: local));
                    }
                    else
                    {
                        actions.Add(new SyncPlanAction.ResolveConflict(local, remote));
                    }
                }
            }
        }

        return FoldRenames(actions);
    }

    /// <summary>
    /// Folds matching (DeleteRemote + Upload) into RenameRemote and (DeleteLocal + Download) into
    /// RenameLocal whenever both entries have non-empty matching <see cref="SyncedFileInfo.Fingerprint"/>.
    /// </summary>
    public static List<SyncPlanAction> FoldRenames(IReadOnlyList<SyncPlanAction> actions)
    {
        var consumed = new HashSet<int>();
        var result = new List<SyncPlanAction>(actions.Count);

        var deleteRemoteIdx = new Dictionary<string, Queue<int>>(StringComparer.OrdinalIgnoreCase);
        var deleteLocalIdx = new Dictionary<string, Queue<int>>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < actions.Count; i++)
        {
            if (actions[i] is SyncPlanAction.DeleteRemote { Remote.Fingerprint: { Length: > 0 } fp })
            {
                if (!deleteRemoteIdx.TryGetValue(fp, out var q))
                    deleteRemoteIdx[fp] = q = new Queue<int>();
                q.Enqueue(i);
            }
            else if (actions[i] is SyncPlanAction.DeleteLocal { Local.Fingerprint: { Length: > 0 } lfp })
            {
                if (!deleteLocalIdx.TryGetValue(lfp, out var q))
                    deleteLocalIdx[lfp] = q = new Queue<int>();
                q.Enqueue(i);
            }
        }

        var replacements = new Dictionary<int, SyncPlanAction>();
        for (var i = 0; i < actions.Count; i++)
        {
            if (actions[i] is SyncPlanAction.Upload { Overwrite: false, Local: { Fingerprint: { Length: > 0 } fp } local }
                && deleteRemoteIdx.TryGetValue(fp, out var rq) && rq.Count > 0)
            {
                var delIdx = rq.Dequeue();
                var del = (SyncPlanAction.DeleteRemote)actions[delIdx];
                consumed.Add(delIdx);
                replacements[i] = new SyncPlanAction.RenameRemote(del.Remote, local);
            }
            else if (actions[i] is SyncPlanAction.Download { ReplaceExisting: null, Remote: { Fingerprint: { Length: > 0 } rfp } remote }
                     && deleteLocalIdx.TryGetValue(rfp, out var lq) && lq.Count > 0)
            {
                var delIdx = lq.Dequeue();
                var del = (SyncPlanAction.DeleteLocal)actions[delIdx];
                consumed.Add(delIdx);
                replacements[i] = new SyncPlanAction.RenameLocal(del.Local, remote);
            }
        }

        for (var i = 0; i < actions.Count; i++)
        {
            if (consumed.Contains(i))
                continue;
            result.Add(replacements.TryGetValue(i, out var replaced) ? replaced : actions[i]);
        }

        return result;
    }
}
