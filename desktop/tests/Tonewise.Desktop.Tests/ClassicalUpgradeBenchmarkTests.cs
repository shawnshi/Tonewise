using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class ClassicalUpgradeBenchmarkTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    [Fact]
    public void ClassicalParser_HandlesExtendedCatalogs_MovementPrefixes_AndEntityRepairs()
    {
        // Extended movement prefixes
        Assert.Equal((1, "快板"), ClassicalMetadataEngine.ParseMovementPrefix("第1乐章：快板"));
        Assert.Equal((3, "如歌的慢板"), ClassicalMetadataEngine.ParseMovementPrefix("第三乐章 - 如歌的慢板"));
        Assert.Equal((2, "Allegretto"), ClassicalMetadataEngine.ParseMovementPrefix("No. 2: Allegretto"));
        Assert.Equal((4, "Molto espressivo"), ClassicalMetadataEngine.ParseMovementPrefix("Var. IV - Molto espressivo"));
        Assert.Equal((2, "Overture"), ClassicalMetadataEngine.ParseMovementPrefix("Act II: Overture"));
        Assert.Equal((2, "Adagio"), ClassicalMetadataEngine.ParseMovementPrefix("II - Adagio"));
        Assert.Equal((2, "Adagio"), ClassicalMetadataEngine.ParseMovementPrefix("02 - Adagio"));

        // Word-boundary guard on catalog colons: "Chopin:1. Nocturne" must still split (not falsely match "op")
        var chopin = ClassicalMetadataEngine.SplitWorkAndMovement("Chopin:1. Nocturne");
        Assert.Equal("Chopin", chopin.Work);
        Assert.Equal("Nocturne", chopin.Movement);
        Assert.Equal(1, chopin.MovementNumber);

        // Extended catalog colon protection
        var wab = ClassicalMetadataEngine.SplitWorkAndMovement("Symphony No. 7 in E major, WAB 107: I. Allegro moderato");
        Assert.Equal("Symphony No. 7 in E major, WAB 107", wab.Work);
        Assert.Equal("Allegro moderato", wab.Movement);
        Assert.Equal(1, wab.MovementNumber);

        var hwv = ClassicalMetadataEngine.SplitWorkAndMovement("Messiah, HWV 56:12: Chorus");
        Assert.Equal("Messiah, HWV 56:12", hwv.Work);
        Assert.Equal("Chorus", hwv.Movement);

        // Unicode hyphen normalization & canonical match key
        Assert.Equal(
            "Carmen-Fantasie, Op. 25",
            ClassicalMetadataEngine.NormalizeClassicalPunctuation("Carmen\u2010Fantasie,  Op. 25"));
        Assert.Equal(
            ClassicalMetadataEngine.BuildCanonicalWorkMatchKey("Carmen\u2010Fantasie, Op. 25"),
            ClassicalMetadataEngine.BuildCanonicalWorkMatchKey("Carmen-Fantasie, Op.25"));
        Assert.Equal(
            ClassicalMetadataEngine.BuildCanonicalWorkMatchKey("Symphony Nr. 7"),
            ClassicalMetadataEngine.BuildCanonicalWorkMatchKey("Symphony No. 7"));

        // Entity repairs & conductor extraction
        Assert.True(ClassicalMetadataEngine.IsEnsembleName("Vienna Philharmoni"));
        Assert.Equal("Vienna Philharmonic", ClassicalMetadataEngine.RepairEnsembleName("Vienna Philharmoni"));
        Assert.Equal("Berlin Philharmonic", ClassicalMetadataEngine.RepairEnsembleName("BPO"));

        var conductors = ClassicalMetadataEngine.ExtractKnownConductors(["Anne-Sophie Mutter", "卡拉扬", "Vienna Philharmonic"]);
        Assert.Equal(["Herbert von Karajan"], conductors);

        var stripped = ClassicalMetadataEngine.StripComposerLeakFromPerformers(
            ["Anton Bruckner", "Vienna Philharmonic"],
            ["Anton Bruckner"]);
        Assert.Equal(["Vienna Philharmonic"], stripped);
    }

    [Fact]
    public async Task L0ClassicalLookup_InfersSequentialMovements_Conductors_AndSiblingConsensus()
    {
        var tracks = new List<ClassicalLookupQuery>
        {
            new("t1", "C:/m/01.flac", "Bruckner/01.flac", "Allegro moderato", ["Herbert von Karajan", "Vienna Philharmonic"],
                "Bruckner: Symphony No. 7", "", ["Anton Bruckner"], [], "Symphony No. 7 in E major, WAB 107", "Allegro moderato",
                null, "Classical", 1989, "Deutsche Grammophon", 1, 1, 1200000, "C:/m"),
            new("t2", "C:/m/02.flac", "Bruckner/02.flac", "Adagio: Sehr feierlich", ["Vienna Philharmonic"],
                "Bruckner: Symphony No. 7", "", ["Anton Bruckner"], [], "Symphony No. 7 in E major, WAB 107", "Adagio: Sehr feierlich",
                null, "Classical", null, "", 1, 2, 1300000, "C:/m"),
            new("t3", "C:/m/03.flac", "Bruckner/03.flac", "Scherzo: Sehr schnell", ["Vienna Philharmonic"],
                "Bruckner: Symphony No. 7", "", ["Anton Bruckner"], ["Herbert von Karajan"], "Symphony No. 7 in E major, WAB 107", "Scherzo: Sehr schnell",
                null, "Classical", 1989, "Deutsche Grammophon", 1, 3, 600000, "C:/m"),
            new("t4", "C:/m/04.flac", "Bruckner/04.flac", "Finale: Bewegt, doch nicht schnell", ["Vienna Philharmonic"],
                "Bruckner: Symphony No. 7", "", ["Anton Bruckner"], ["Herbert von Karajan"], "Symphony No. 7 in E major, WAB 107", "Finale: Bewegt, doch nicht schnell",
                null, "Classical", 1989, "Deutsche Grammophon", 1, 4, 750000, "C:/m"),
        };

        var svc = new ClassicalMetadataLookupService(new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var results = await svc.EnrichBatchAsync(tracks, tracks, enableOnlineLookup: false);

        Assert.Equal(4, results.Count);
        Assert.Equal("1", results[0].Suggestions["movement_number"].Value);
        Assert.Equal("2", results[1].Suggestions["movement_number"].Value);
        Assert.Equal("3", results[2].Suggestions["movement_number"].Value);
        Assert.Equal("4", results[3].Suggestions["movement_number"].Value);

        // Track 1 extracted Karajan from Artists; Track 2 got Karajan, DG, 1989 from sibling consensus
        Assert.Contains("Herbert von Karajan", results[0].Suggestions["conductors_json"].Value);
        Assert.Contains("Herbert von Karajan", results[1].Suggestions["conductors_json"].Value);
        Assert.Equal("Deutsche Grammophon", results[1].Suggestions["publisher"].Value);
        Assert.Equal("1989", results[1].Suggestions["year"].Value);
    }

    [Fact]
    public async Task L1OpenOpus_AndL15MusicBrainzWorkTree_ResolveCanonicalClassicalMetadata()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.Contains("api.openopus.org/composer/list/search/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"composers":[{"id":"34","complete_name":"Claude Debussy","epoch":"Late Romantic"}]}
                        """, Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("api.openopus.org/work/list/composer/34/genre/all.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"works":[
                          {"title":"Suite bergamasque, L. 75","subtitle":"Clair de lune","genre":"Keyboard"},
                          {"title":"La mer, L. 109","subtitle":"","genre":"Orchestral"}
                        ]}
                        """, Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("musicbrainz.org/ws/2/recording/mb-rec-1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "id": "mb-rec-1",
                          "relations": [
                            {"type":"conductor","target-type":"artist","artist":{"name":"Claudio Abbado"}},
                            {
                              "type":"performance","target-type":"work",
                              "work":{
                                "title":"Suite bergamasque, L. 75: III. Clair de lune",
                                "relations":[
                                  {"type":"composer","target-type":"artist","artist":{"name":"Claude Debussy"}},
                                  {"type":"parts","direction":"backward","ordering-key":3,"target-type":"work","work":{"title":"Suite bergamasque, L. 75"}}
                                ]
                              }
                            }
                          ],
                          "releases":[
                            {"date":"1990-05-01","label-info":[{"label":{"name":"Deutsche Grammophon"}}]}
                          ]
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var svc = new ClassicalMetadataLookupService(new HttpClient(handler));
        var query = new ClassicalLookupQuery(
            TrackUid: "deb-1",
            FullPath: "C:/m/clair.flac",
            RelPath: "Debussy/clair.flac",
            Title: "Clair de lune (L. 75)",
            Artists: ["Alexis Weissenberg"],
            Album: "Debussy: Piano Works",
            AlbumArtist: "",
            Composers: ["Debussy"],
            Conductors: [],
            WorkName: "",
            MovementName: "",
            MovementNumber: null,
            Genre: "Classical",
            Year: null,
            Publisher: "",
            DiscNumber: 1,
            TrackNumber: 3,
            DurationMs: 310000,
            AlbumDirectory: "C:/m",
            MusicBrainzRecordingId: "mb-rec-1");

        var result = await svc.EnrichTrackAsync(query, sibling: null, enableOnlineLookup: true);

        Assert.Equal("Suite bergamasque, L. 75", result.Suggestions["work_name"].Value);
        Assert.Equal("Clair de lune", result.Suggestions["movement_name"].Value);
        Assert.Equal("3", result.Suggestions["movement_number"].Value);
        Assert.Contains("Claudio Abbado", result.Suggestions["conductors_json"].Value);
        Assert.Equal("Deutsche Grammophon", result.Suggestions["publisher"].Value);
        Assert.Equal("1990", result.Suggestions["year"].Value);
    }

    [Fact]
    public void SixCategoryClassicalAudit_EnforcesStrictA2OptInStagingGovernance_AndRollback()
    {
        var tracks = new List<ClassicalLookupQuery>
        {
            // 1. Unsplit work == title (Corelli) + missing movement & movement_number
            new("uid-corelli", "C:/m/c1.flac", "Corelli/c1.flac",
                "Concerti Grossi, Op. 6: I. Largo", ["Arcangelo Corelli", "The English Concert"],
                "Corelli: Concerti Grossi", "", ["Arcangelo Corelli"], [],
                "Concerti Grossi, Op. 6: I. Largo", "", null, "Classical", 1988, "Archiv Produktion", 1, 1, 240000, "C:/m/corelli"),
            // 2. Sarasate Unicode hyphen fragmentation + truncated ensemble "Vienna Philharmoni"
            new("uid-sar-1", "C:/m/s1.flac", "Sarasate/s1.flac",
                "I. Introduction", ["Anne-Sophie Mutter", "Vienna Philharmoni"],
                "Carmen-Fantasie", "", ["Pablo de Sarasate"], ["James Levine"],
                "Carmen\u2010Fantasie, Op. 25", "Introduction", 1, "Classical", 1993, "Deutsche Grammophon", 1, 1, 200000, "C:/m/sar"),
            new("uid-sar-2", "C:/m/s2.flac", "Sarasate/s2.flac",
                "II. Moderato", ["Anne-Sophie Mutter", "Vienna Philharmonic"],
                "Carmen-Fantasie", "", ["Pablo de Sarasate"], ["James Levine"],
                "Carmen-Fantasie, Op. 25", "Moderato", 2, "Classical", 1993, "Deutsche Grammophon", 1, 2, 210000, "C:/m/sar"),
            // 3. Bruckner work fragmentation ("Symphony no. 7" vs "Symphony No. 7 in E major, WAB 107") + composer leak in artists
            new("uid-brk-1", "C:/m/b1.flac", "Bruckner/b1.flac",
                "I. Allegro moderato", ["Anton Bruckner", "Vienna Philharmonic"],
                "Bruckner 7", "", ["Anton Bruckner"], ["Herbert von Karajan"],
                "Symphony no. 7", "Allegro moderato", 1, "Classical", 1989, "Deutsche Grammophon", 1, 1, 1200000, "C:/m/brk"),
            new("uid-brk-2", "C:/m/b2.flac", "Bruckner/b2.flac",
                "II. Adagio", ["Vienna Philharmonic"],
                "Bruckner 7", "", ["Anton Bruckner"], ["Herbert von Karajan"],
                "Symphony No. 7 in E major, WAB 107", "Adagio", 2, "Classical", 1989, "Deutsche Grammophon", 1, 2, 1300000, "C:/m/brk"),
        };

        var report = ClassicalAuditAndMaintenanceService.AuditClassicalLibrary(tracks);

        Assert.Equal(5, report.TotalClassicalTracks);
        Assert.True(report.UnsplitWorkMovementCount >= 1);
        Assert.True(report.WorkFragmentationGroupCount >= 2); // Sarasate + Bruckner
        Assert.True(report.PerformerEntityPollutionCount >= 2); // Corelli/Bruckner composer leak + Vienna Philharmoni repair

        // Strict A2 law: every opt-in cleanup proposal MUST have confidence <= 0.78 and SourceTag starting with classical-audit:cleanup:
        Assert.NotEmpty(report.OptInCleanupProposals);
        Assert.All(report.OptInCleanupProposals, p =>
        {
            Assert.True(p.Confidence <= ClassicalAuditAndMaintenanceService.MaxOptInCleanupConfidence,
                $"Cleanup proposal {p.ProposalId} exceeded max opt-in confidence: {p.Confidence}");
            Assert.StartsWith("classical-audit:cleanup:", p.SourceTag, StringComparison.Ordinal);
        });

        // Verify in real SQLite StagingDiffStore: auto-commit (>= 0.80) MUST NOT overwrite dirty fields!
        string tempDir = Path.Combine(Path.GetTempPath(), $"tonewise-classical-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, ".tonewise", "manifest.db");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        try
        {
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using (var createCmd = conn.CreateCommand())
                {
                    createCmd.CommandText = Tonewise.SyncHost.ManifestSchemaProvider.ManifestSql;
                    createCmd.ExecuteNonQuery();
                }
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_blake3, rel_path, file_size, mtime_ms,
                        codec, sample_rate_hz, duration_ms, title, artists_json,
                        composers_json, conductors_json, work_name, movement_name, movement_number,
                        publisher, year
                    ) VALUES
                        ('uid-sar-1', X'01', X'01', 'Sarasate/s1.flac', 1000, 1, 'FLAC', 44100, 200000, 'I. Introduction','["Anne-Sophie Mutter","Vienna Philharmoni"]','["Pablo de Sarasate"]','["James Levine"]','Carmen‐Fantasie, Op. 25','Introduction',1,'Deutsche Grammophon',1993),
                        ('uid-brk-1', X'02', X'02', 'Bruckner/b1.flac', 1000, 1, 'FLAC', 44100, 1200000, 'I. Allegro moderato','["Anton Bruckner","Vienna Philharmonic"]','["Anton Bruckner"]','["Herbert von Karajan"]','Symphony no. 7','Allegro moderato',1,'Deutsche Grammophon',1989);
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new StagingDiffStore(dbPath, tempDir, failOnMissingPhysicalFile: false);
            var (fillCount, cleanupCount) = ClassicalAuditAndMaintenanceService.EnqueueAuditProposals(store, report, includeOptInCleanups: true);
            Assert.True(cleanupCount >= 3);

            // Running default high-confidence commit (>= 0.80) must NOT touch uid-sar-1 or uid-brk-1 existing fields
            var autoCommit = store.CommitApprovedBatch(autoApproveThreshold: 0.80);
            Assert.DoesNotContain("uid-sar-1", autoCommit.CommittedTrackUids ?? []);
            Assert.DoesNotContain("uid-brk-1", autoCommit.CommittedTrackUids ?? []);

            // Explicitly approve the Sarasate ensemble repair proposal and commit
            var sarArtistProposal = store.GetPendingProposals()
                .First(p => p.TrackUid == "uid-sar-1" && p.FieldName == "artists_json");
            Assert.Contains("Vienna Philharmonic", sarArtistProposal.SuggestedValue);
            store.SetProposalApproval(sarArtistProposal.ProposalId, approved: true);

            var explicitCommit = store.CommitApprovedBatch(autoApproveThreshold: 0.99);
            Assert.Equal(1, explicitCommit.CommittedCount);

            // Rollback restores original value cleanly
            var rb = store.RollbackBatchDetailed(explicitCommit.BatchId);
            Assert.Equal(1, rb.RolledBackCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WorkLevelMaintenance_RenumbersMovementsSequentially_AndBuildsBatchMetadataEdits()
    {
        var workTracks = new List<ClassicalLookupQuery>
        {
            new("m2", "C:/m/02.flac", "02.flac", "Adagio", [], "Alb", "", ["Beethoven"], [], "Sym 9", "Adagio", 5, "Classical", 1980, "", 1, 2, 1000, "C:/m"),
            new("m1", "C:/m/01.flac", "01.flac", "Allegro", [], "Alb", "", ["Beethoven"], [], "Sym 9", "Allegro", null, "Classical", 1980, "", 1, 1, 1000, "C:/m"),
            new("m3", "C:/m/03.flac", "03.flac", "Presto", [], "Alb", "", ["Beethoven"], [], "Sym 9", "Presto", 3, "Classical", 1980, "", 1, 3, 1000, "C:/m"),
        };

        var renumberEdits = ClassicalAuditAndMaintenanceService.BuildSequentialMovementRenumberEdits(workTracks);
        Assert.Equal(2, renumberEdits.Count); // m1 -> 1, m2 -> 2; m3 already 3
        Assert.Equal("m1", renumberEdits[0].TrackUid);
        Assert.Equal("1", renumberEdits[0].Updates["movement_number"]);
        Assert.Equal("m2", renumberEdits[1].TrackUid);
        Assert.Equal("2", renumberEdits[1].Updates["movement_number"]);

        var batchEdits = ClassicalAuditAndMaintenanceService.BuildWorkBatchMetadataEdits(
            workTracks,
            newWorkName: "Symphony No. 9 in D minor, Op. 125",
            newConductors: ["Wilhelm Furtwängler"],
            newPublisher: "EMI Classics");
        Assert.Equal(3, batchEdits.Count);
        Assert.All(batchEdits, e =>
        {
            Assert.Equal("Symphony No. 9 in D minor, Op. 125", e.Updates["work_name"]);
            Assert.Contains("Wilhelm Furtwängler", e.Updates["conductors_json"]);
            Assert.Equal("EMI Classics", e.Updates["publisher"]);
        });
    }

    [Fact]
    public void WorkFragmentation_DoesNotFalseMergeGenericOrUnnumberedWorksIntoSpecificWork()
    {
        var tracks = new List<ClassicalLookupQuery>
        {
            new("b1", "C:/m/b1.flac", "b1.flac", "Mov 1", [], "Alb", "", ["Ludwig van Beethoven"], [],
                "Piano Sonata", "Mov 1", 1, "Classical", 1980, "", 1, 1, 1000, "C:/m"),
            new("b2", "C:/m/b2.flac", "b2.flac", "Mov 1", [], "Alb", "", ["Ludwig van Beethoven"], [],
                "Piano Sonata No. 14 in C-sharp minor, Op. 27 No. 2", "Mov 1", 1, "Classical", 1980, "", 1, 2, 1000, "C:/m"),
            new("b3", "C:/m/b3.flac", "b3.flac", "Mov 1", [], "Alb", "", ["Ludwig van Beethoven"], [],
                "String Quartet, Op. 18", "Mov 1", 1, "Classical", 1980, "", 1, 3, 1000, "C:/m"),
            new("b4", "C:/m/b4.flac", "b4.flac", "Mov 1", [], "Alb", "", ["Ludwig van Beethoven"], [],
                "String Quartet, Op. 18 No. 1", "Mov 1", 1, "Classical", 1980, "", 1, 4, 1000, "C:/m"),
        };

        var report = ClassicalAuditAndMaintenanceService.AuditClassicalLibrary(tracks);
        Assert.Equal(0, report.WorkFragmentationGroupCount);
        Assert.DoesNotContain(report.OptInCleanupProposals, p => p.SourceTag == "classical-audit:cleanup:work-unify");
    }
}
