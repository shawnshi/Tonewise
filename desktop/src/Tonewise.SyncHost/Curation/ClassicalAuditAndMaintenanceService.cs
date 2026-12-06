using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost.Curation;

public sealed record ClassicalAuditReport(
    int TotalClassicalTracks,
    int MissingMovementNumberCount,
    int UnsplitWorkMovementCount,
    int MisplacedOrMissingConductorCount,
    int WorkFragmentationGroupCount,
    int WorkFragmentationTrackCount,
    int PerformerEntityPollutionCount,
    int MissingLabelOrYearCount,
    IReadOnlyList<TagDiffProposal> FillMissingProposals,
    IReadOnlyList<TagDiffProposal> OptInCleanupProposals
)
{
    public int TotalProposals => FillMissingProposals.Count + OptInCleanupProposals.Count;

    public string FormatSummary() =>
        $"古典健康审计完成（{TotalClassicalTracks} 首）：补缺提案 {FillMissingProposals.Count} 条，" +
        $"待审清洗提案 {OptInCleanupProposals.Count} 条" +
        $"（缺乐章号 {MissingMovementNumberCount} / 未拆乐章 {UnsplitWorkMovementCount} / " +
        $"缺指挥 {MisplacedOrMissingConductorCount} / 作品分裂 {WorkFragmentationGroupCount} 组({WorkFragmentationTrackCount}首) / " +
        $"演职员污染 {PerformerEntityPollutionCount} / 缺厂牌年份 {MissingLabelOrYearCount}）";
}

/// <summary>
/// 6-category classical library health audit and work-level atomic maintenance service.
/// Governance contract (A2):
/// - Missing fields emit Fill-Missing proposals (`forceOverwriteUnlocked: false`, confidence 0.84-0.92).
/// - Dirty-field cleanups and work merges emit Opt-In Cleanup proposals (`forceOverwriteUnlocked: true`,
///   `SourceTag = "classical-audit:cleanup:*"`) with confidence strictly capped at &lt;= 0.78 so they are
///   NEVER auto-committed by high-confidence batch commit (&gt;= 0.80) without explicit user approval.
/// </summary>
public static class ClassicalAuditAndMaintenanceService
{
    public const double MaxOptInCleanupConfidence = 0.78;
    private static readonly JsonSerializerOptions Utf8JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ClassicalAuditReport AuditClassicalLibrary(IReadOnlyList<ClassicalLookupQuery> tracks)
    {
        if (tracks.Count == 0)
        {
            return new ClassicalAuditReport(0, 0, 0, 0, 0, 0, 0, 0, [], []);
        }

        var siblingMap = ClassicalMetadataLookupService.BuildClassicalSiblingConsensus(tracks);
        var fillProposals = new Dictionary<string, TagDiffProposal>(StringComparer.Ordinal);
        var cleanupProposals = new Dictionary<string, TagDiffProposal>(StringComparer.Ordinal);

        int missingMvtNumCount = 0;
        int unsplitCount = 0;
        int missingCondCount = 0;
        int performerPollutionCount = 0;
        int missingLabelOrYearCount = 0;

        static void AddProposal(Dictionary<string, TagDiffProposal> bag, TagDiffProposal p)
        {
            if (!bag.TryGetValue(p.ProposalId, out var existing) || p.Confidence > existing.Confidence)
            {
                bag[p.ProposalId] = p;
            }
        }

        foreach (var t in tracks)
        {
            string albumKey = $"{(t.AlbumDirectory ?? "").Trim().ToLowerInvariant()}|{(t.Album ?? "").Trim().ToLowerInvariant()}";
            siblingMap.TryGetValue(albumKey, out var sibling);

            bool missingWork = string.IsNullOrWhiteSpace(t.WorkName);
            bool missingMvt = string.IsNullOrWhiteSpace(t.MovementName);
            bool missingMvtNum = t.MovementNumber is null or <= 0;
            bool missingCond = t.Conductors.Count == 0;
            bool missingPub = string.IsNullOrWhiteSpace(t.Publisher);
            bool missingYear = t.Year is null or <= 0;

            // === Category 1 & 2: Unsplit Work/Movement & Missing Movement Number ===
            var parsedFromTitle = ClassicalMetadataEngine.SplitWorkAndMovement(t.Title);
            var parsedWithExplicit = ClassicalMetadataEngine.SplitWorkAndMovement(
                t.Title,
                missingWork ? null : t.WorkName,
                missingMvt ? null : t.MovementName,
                missingMvtNum ? null : t.MovementNumber);

            if (missingMvtNum)
            {
                missingMvtNumCount++;
                int? inferredNum = parsedWithExplicit.MovementNumber ?? parsedFromTitle.MovementNumber;
                if (inferredNum is int num and > 0)
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:movement_number",
                        TrackUid: t.TrackUid,
                        FieldName: "movement_number",
                        OriginalValue: null,
                        SuggestedValue: num.ToString(CultureInfo.InvariantCulture),
                        Confidence: 0.90,
                        SourceTag: "classical-audit:fill:mvt-prefix"));
                }
                else if (sibling is not null && sibling.SequentialMovementNumbers.TryGetValue(t.TrackUid, out int seqNum))
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:movement_number",
                        TrackUid: t.TrackUid,
                        FieldName: "movement_number",
                        OriginalValue: null,
                        SuggestedValue: seqNum.ToString(CultureInfo.InvariantCulture),
                        Confidence: 0.85,
                        SourceTag: "classical-audit:fill:mvt-seq"));
                }
            }

            bool workEqualsTitle = !missingWork
                && string.Equals(t.WorkName.Trim(), t.Title.Trim(), StringComparison.OrdinalIgnoreCase);

            if ((missingWork || missingMvt || workEqualsTitle)
                && !string.IsNullOrWhiteSpace(parsedFromTitle.Work)
                && !string.IsNullOrWhiteSpace(parsedFromTitle.Movement)
                && !string.Equals(parsedFromTitle.Work, parsedFromTitle.Movement, StringComparison.OrdinalIgnoreCase))
            {
                unsplitCount++;
                string normWork = ClassicalMetadataEngine.NormalizeClassicalPunctuation(parsedFromTitle.Work);
                string normMvt = ClassicalMetadataEngine.NormalizeClassicalPunctuation(parsedFromTitle.Movement);

                if (missingWork)
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:work_name",
                        TrackUid: t.TrackUid,
                        FieldName: "work_name",
                        OriginalValue: null,
                        SuggestedValue: normWork,
                        Confidence: 0.85,
                        SourceTag: "classical-audit:fill:work-split"));
                }
                else if (workEqualsTitle && !string.Equals(normWork, t.WorkName.Trim(), StringComparison.Ordinal))
                {
                    AddProposal(cleanupProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:work_name:cleanup",
                        TrackUid: t.TrackUid,
                        FieldName: "work_name",
                        OriginalValue: t.WorkName,
                        SuggestedValue: normWork,
                        Confidence: 0.76,
                        SourceTag: "classical-audit:cleanup:unsplit-work"));
                }

                if (missingMvt)
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:movement_name",
                        TrackUid: t.TrackUid,
                        FieldName: "movement_name",
                        OriginalValue: null,
                        SuggestedValue: normMvt,
                        Confidence: 0.86,
                        SourceTag: "classical-audit:fill:work-split"));
                }
            }

            // === Category 3: Misplaced or Missing Conductor ===
            if (missingCond)
            {
                missingCondCount++;
                var candidates = new List<string>(t.Artists);
                if (!string.IsNullOrWhiteSpace(t.AlbumArtist)) candidates.Add(t.AlbumArtist);
                foreach (string? text in new[] { t.Album, t.RelPath })
                {
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    foreach (string part in text.Split(['/', '\\', '-', '–', '—', ',', ';', '(', ')', '[', ']', '·'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        string trimmed = part.Trim();
                        if (trimmed.Length >= 4) candidates.Add(trimmed);
                    }
                }

                var detected = ClassicalMetadataEngine.ExtractKnownConductors(candidates);
                if (detected.Count > 0)
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:conductors_json",
                        TrackUid: t.TrackUid,
                        FieldName: "conductors_json",
                        OriginalValue: null,
                        SuggestedValue: JsonSerializer.Serialize(detected, Utf8JsonOptions),
                        Confidence: 0.90,
                        SourceTag: "classical-audit:fill:conductor-dict"));
                }
                else if (sibling is { Conductors.Count: > 0 })
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:conductors_json",
                        TrackUid: t.TrackUid,
                        FieldName: "conductors_json",
                        OriginalValue: null,
                        SuggestedValue: JsonSerializer.Serialize(sibling.Conductors, Utf8JsonOptions),
                        Confidence: 0.86,
                        SourceTag: "classical-audit:fill:sibling-conductor"));
                }
            }

            // === Category 5: Performer Entity Pollution (Composer leak & Truncated Ensemble) ===
            if (t.Artists.Count > 0)
            {
                var cleaned = ClassicalMetadataEngine.StripComposerLeakFromPerformers(t.Artists, t.Composers)
                    .Select(a => ClassicalMetadataEngine.RepairEnsembleName(a) ?? a.Trim())
                    .Where(a => a.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                bool changed = cleaned.Count > 0
                    && (cleaned.Count != t.Artists.Count
                        || !cleaned.SequenceEqual(t.Artists, StringComparer.Ordinal));

                if (changed)
                {
                    performerPollutionCount++;
                    AddProposal(cleanupProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:artists_json:cleanup",
                        TrackUid: t.TrackUid,
                        FieldName: "artists_json",
                        OriginalValue: JsonSerializer.Serialize(t.Artists, Utf8JsonOptions),
                        SuggestedValue: JsonSerializer.Serialize(cleaned, Utf8JsonOptions),
                        Confidence: 0.76,
                        SourceTag: "classical-audit:cleanup:performer-hygiene"));
                }
            }

            // === Category 6: Missing Classical Label (Publisher) or Year ===
            if (missingPub || missingYear)
            {
                missingLabelOrYearCount++;
                if (missingPub && !string.IsNullOrWhiteSpace(sibling?.Publisher))
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:publisher",
                        TrackUid: t.TrackUid,
                        FieldName: "publisher",
                        OriginalValue: null,
                        SuggestedValue: sibling.Publisher,
                        Confidence: 0.87,
                        SourceTag: "classical-audit:fill:sibling-publisher"));
                }
                if (missingYear && sibling?.Year is int sy and > 1880 and <= 2100)
                {
                    AddProposal(fillProposals, new TagDiffProposal(
                        ProposalId: $"{t.TrackUid}:year",
                        TrackUid: t.TrackUid,
                        FieldName: "year",
                        OriginalValue: null,
                        SuggestedValue: sy.ToString(CultureInfo.InvariantCulture),
                        Confidence: 0.86,
                        SourceTag: "classical-audit:fill:sibling-year"));
                }
            }
        }

        // === Category 4: Work Fragmentation Detection ===
        var (fragGroups, fragTracks) = DetectWorkFragmentation(tracks, cleanupProposals);

        return new ClassicalAuditReport(
            TotalClassicalTracks: tracks.Count,
            MissingMovementNumberCount: missingMvtNumCount,
            UnsplitWorkMovementCount: unsplitCount,
            MisplacedOrMissingConductorCount: missingCondCount,
            WorkFragmentationGroupCount: fragGroups,
            WorkFragmentationTrackCount: fragTracks,
            PerformerEntityPollutionCount: performerPollutionCount,
            MissingLabelOrYearCount: missingLabelOrYearCount,
            FillMissingProposals: fillProposals.Values.ToList(),
            OptInCleanupProposals: cleanupProposals.Values.ToList()
        );
    }

    private static (int GroupCount, int TrackCount) DetectWorkFragmentation(
        IReadOnlyList<ClassicalLookupQuery> tracks,
        Dictionary<string, TagDiffProposal> cleanupProposals)
    {
        int fragGroups = 0;
        int fragTracks = 0;

        var withWork = tracks.Where(t => !string.IsNullOrWhiteSpace(t.WorkName)).ToList();
        var byComposer = withWork.GroupBy(
            t =>
            {
                string c = t.Composers.FirstOrDefault() ?? "";
                return string.IsNullOrWhiteSpace(c) ? "" : ArtistEntitySplitter.NormalizeComposerName(c).ToLowerInvariant();
            },
            StringComparer.Ordinal);

        foreach (var compGroup in byComposer)
        {
            if (string.IsNullOrEmpty(compGroup.Key)) continue;

            // Phase 4a: Exact canonical match key collisions (Unicode hyphen, case, catalog spacing, Nr. vs No.)
            var keyBuckets = compGroup
                .GroupBy(t => ClassicalMetadataEngine.BuildCanonicalWorkMatchKey(t.WorkName), StringComparer.Ordinal)
                .Where(g => !string.IsNullOrEmpty(g.Key))
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            // Phase 4b: Unambiguous prefix enrichment within same composer
            // e.g. "symphony no 7" -> "symphony no 7 in e major wab 107" when exactly 1 richer key starts with it + " ".
            // Safety guard: require shortKey to carry an explicit work/catalog discriminator (e.g. "no 7" or catalog signature)
            // and reject merges where the suffix introduces a new sub-work number ("no N") or conflicting catalog signature.
            var mergedKeys = new Dictionary<string, string>(StringComparer.Ordinal);
            var allKeys = keyBuckets.Keys.ToList();
            foreach (string shortKey in allKeys)
            {
                if (shortKey.Length < 8) continue;
                bool hasWorkNumber = Regex.IsMatch(shortKey, @"\bno\s+\d+\b", RegexOptions.CultureInvariant);
                string? shortCat = ClassicalMetadataLookupService.ExtractCatalogSignature(shortKey);
                if (!hasWorkNumber && shortCat is null) continue;

                var richerMatches = allKeys
                    .Where(k =>
                    {
                        if (k.Length <= shortKey.Length + 3 || !k.StartsWith(shortKey + " ", StringComparison.Ordinal))
                            return false;
                        string suffix = k[(shortKey.Length + 1)..];
                        if (!hasWorkNumber && Regex.IsMatch(suffix, @"\bno\s+\d+\b", RegexOptions.CultureInvariant))
                            return false;
                        string? kCat = ClassicalMetadataLookupService.ExtractCatalogSignature(k);
                        if (shortCat is not null && kCat is not null && !string.Equals(shortCat, kCat, StringComparison.Ordinal))
                            return false;
                        return true;
                    })
                    .ToList();
                if (richerMatches.Count == 1)
                {
                    mergedKeys[shortKey] = richerMatches[0];
                }
            }

            // Build unified clusters
            var clusters = new Dictionary<string, List<ClassicalLookupQuery>>(StringComparer.Ordinal);
            foreach (var kv in keyBuckets)
            {
                string root = kv.Key;
                while (mergedKeys.TryGetValue(root, out string? parent))
                {
                    root = parent;
                }
                if (!clusters.TryGetValue(root, out var list))
                {
                    list = [];
                    clusters[root] = list;
                }
                list.AddRange(kv.Value);
            }

            foreach (var cluster in clusters.Values)
            {
                var distinctRawWorks = cluster
                    .Select(t => t.WorkName.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (distinctRawWorks.Count <= 1) continue;

                // Elect the cleanest, richest canonical WorkName
                string canonical = ElectCanonicalWorkName(cluster);
                var affected = cluster
                    .Where(t => !string.Equals(t.WorkName.Trim(), canonical, StringComparison.Ordinal))
                    .ToList();

                if (affected.Count == 0) continue;

                int addedForGroup = 0;
                foreach (var t in affected)
                {
                    string pid = $"{t.TrackUid}:work_name:cleanup";
                    if (!cleanupProposals.ContainsKey(pid))
                    {
                        cleanupProposals[pid] = new TagDiffProposal(
                            ProposalId: pid,
                            TrackUid: t.TrackUid,
                            FieldName: "work_name",
                            OriginalValue: t.WorkName,
                            SuggestedValue: canonical,
                            Confidence: 0.75,
                            SourceTag: "classical-audit:cleanup:work-unify");
                        addedForGroup++;
                    }
                }
                if (addedForGroup > 0)
                {
                    fragGroups++;
                    fragTracks += addedForGroup;
                }
            }
        }

        return (fragGroups, fragTracks);
    }

    private static string ElectCanonicalWorkName(IReadOnlyList<ClassicalLookupQuery> cluster)
    {
        return cluster
            .GroupBy(t => ClassicalMetadataEngine.NormalizeClassicalPunctuation(t.WorkName), StringComparer.Ordinal)
            .OrderByDescending(g => ClassicalMetadataLookupService.ExtractCatalogSignature(g.Key) is not null ? 1 : 0)
            .ThenByDescending(g => g.Key.Length)
            .ThenByDescending(g => g.Count())
            .Select(g => g.Key)
            .First();
    }

    /// <summary>
    /// Enqueues both safe Fill-Missing proposals and explicit Opt-In Cleanup proposals into <see cref="StagingDiffStore"/>.
    /// Fill-Missing uses <c>forceOverwriteUnlocked: false</c>; Opt-In Cleanup uses <c>forceOverwriteUnlocked: true</c>
    /// with confidence strictly capped at &lt;= 0.78 so users must explicitly approve them in Inbox Audit.
    /// </summary>
    public static (int FillEnqueued, int CleanupEnqueued) EnqueueAuditProposals(
        StagingDiffStore store,
        ClassicalAuditReport report,
        bool includeOptInCleanups = true)
    {
        int fillCount = report.FillMissingProposals.Count > 0
            ? store.EnqueueProposals(report.FillMissingProposals, forceOverwriteUnlocked: false)
            : 0;

        int cleanupCount = 0;
        if (includeOptInCleanups && report.OptInCleanupProposals.Count > 0)
        {
            var capped = report.OptInCleanupProposals
                .Select(p => p.Confidence > MaxOptInCleanupConfidence
                    ? p with { Confidence = MaxOptInCleanupConfidence }
                    : p)
                .ToList();
            cleanupCount = store.EnqueueProposals(capped, forceOverwriteUnlocked: true);
        }

        return (fillCount, cleanupCount);
    }

    /// <summary>
    /// Generates atomic per-track edits that renumber all movements of a classical work sequentially 1..N
    /// ordered by DiscNumber, TrackNumber, and RelPath.
    /// </summary>
    public static IReadOnlyList<(string TrackUid, Dictionary<string, string?> Updates)> BuildSequentialMovementRenumberEdits(
        IReadOnlyList<ClassicalLookupQuery> workTracks)
    {
        if (workTracks.Count == 0) return [];
        var ordered = workTracks
            .OrderBy(t => t.DiscNumber)
            .ThenBy(t => t.TrackNumber > 0 ? t.TrackNumber : int.MaxValue)
            .ThenBy(t => t.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var edits = new List<(string TrackUid, Dictionary<string, string?> Updates)>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            int targetNum = i + 1;
            if (ordered[i].MovementNumber == targetNum) continue;
            edits.Add((ordered[i].TrackUid, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["movement_number"] = targetNum.ToString(CultureInfo.InvariantCulture),
            }));
        }
        return edits;
    }

    /// <summary>
    /// Generates atomic per-track edits for unifying metadata across all movements of a classical work.
    /// </summary>
    public static IReadOnlyList<(string TrackUid, Dictionary<string, string?> Updates)> BuildWorkBatchMetadataEdits(
        IReadOnlyList<ClassicalLookupQuery> workTracks,
        string? newWorkName = null,
        IReadOnlyList<string>? newComposers = null,
        IReadOnlyList<string>? newConductors = null,
        string? newPublisher = null)
    {
        if (workTracks.Count == 0) return [];
        var edits = new List<(string TrackUid, Dictionary<string, string?> Updates)>(workTracks.Count);

        foreach (var t in workTracks)
        {
            var updates = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (newWorkName is not null)
            {
                updates["work_name"] = newWorkName.Trim();
            }
            if (newComposers is not null)
            {
                updates["composers_json"] = JsonSerializer.Serialize(newComposers.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList(), Utf8JsonOptions);
            }
            if (newConductors is not null)
            {
                updates["conductors_json"] = JsonSerializer.Serialize(newConductors.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList(), Utf8JsonOptions);
            }
            if (newPublisher is not null)
            {
                updates["publisher"] = newPublisher.Trim();
            }

            if (updates.Count > 0)
            {
                edits.Add((t.TrackUid, updates));
            }
        }

        return edits;
    }
}
