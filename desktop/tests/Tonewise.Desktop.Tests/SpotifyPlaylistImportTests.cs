using System.Net;
using System.Text;
using Tonewise.SyncHost.Playlists;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class SpotifyPlaylistImportTests
{
    private const string EmbedHtml2010s = """
        <!DOCTYPE html>
        <html lang="en">
          <head><title>All Out 2010s | Spotify</title></head>
          <body>
            <script id="__NEXT_DATA__" type="application/json">
            {
              "props": {
                "pageProps": {
                  "state": {
                    "data": {
                      "entity": {
                        "type": "playlist",
                        "id": "37i9dQZF1DX5Ejj0EkURtP",
                        "name": "All Out 2010s",
                        "trackList": [
                          {
                            "entityType": "track",
                            "title": "Beauty And A Beat",
                            "subtitle": "Justin Bieber,\u00A0Nicki Minaj",
                            "duration": 227986
                          },
                          {
                            "entityType": "track",
                            "title": "Feel So Close - Radio Edit",
                            "subtitle": "Calvin Harris",
                            "duration": 206413
                          },
                          {
                            "entityType": "episode",
                            "title": "Podcast Episode Should Be Skipped",
                            "subtitle": "Host",
                            "duration": 60000
                          },
                          {
                            "entityType": "track",
                            "title": "I Took A Pill In Ibiza - Seeb Remix",
                            "subtitle": "Mike Posner,\u00A0Seeb",
                            "duration": 197933
                          }
                        ]
                      }
                    }
                  }
                }
              }
            }
            </script>
          </body>
        </html>
        """;

    private const string EmbedHtml2000s = """
        <!DOCTYPE html>
        <html lang="en">
          <head><title>All Out 2000s - Spotify</title></head>
          <body>
            <script id="__NEXT_DATA__" type="application/json">
            {
              "props": {
                "pageProps": {
                  "state": {
                    "data": {
                      "entity": {
                        "type": "playlist",
                        "id": "37i9dQZF1DX4o1oenSJRJd",
                        "name": "All Out 2000s",
                        "trackList": [
                          {
                            "entityType": "track",
                            "title": "Oops!...I Did It Again",
                            "subtitle": "Britney Spears",
                            "duration": 211160
                          },
                          {
                            "entityType": "track",
                            "title": "The Sweet Escape",
                            "subtitle": "Gwen Stefani,\u00A0Akon",
                            "duration": 246466
                          }
                        ]
                      }
                    }
                  }
                }
              }
            }
            </script>
          </body>
        </html>
        """;

    [Theory]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DX5Ejj0EkURtP", "37i9dQZF1DX5Ejj0EkURtP")]
    [InlineData("https://open.spotify.com/intl-zh/playlist/37i9dQZF1DX4o1oenSJRJd?si=abc123", "37i9dQZF1DX4o1oenSJRJd")]
    [InlineData("https://open.spotify.com/user/spotify/playlist/37i9dQZF1DX5Ejj0EkURtP", "37i9dQZF1DX5Ejj0EkURtP")]
    [InlineData("https://open.spotify.com/embed/playlist/37i9dQZF1DX5Ejj0EkURtP", "37i9dQZF1DX5Ejj0EkURtP")]
    [InlineData("spotify:playlist:37i9dQZF1DX4o1oenSJRJd", "37i9dQZF1DX4o1oenSJRJd")]
    public void TryExtractSpotifyPlaylistId_SupportsAllPlaylistFormats(string input, string expectedId)
    {
        Assert.True(PlaylistImporter.TryExtractSpotifyPlaylistId(input, out string id));
        Assert.Equal(expectedId, id);
    }

    [Fact]
    public async Task FetchAndParseUrlAsync_RewritesSpotifyUrlsAndUris_CleansNbsp_AndResolvesShortLinkRedirects()
    {
        var handler = new StubSpotifyHttpHandler();
        using var http = new HttpClient(handler);

        var p1 = await PlaylistImporter.FetchAndParseUrlAsync(
            "https://open.spotify.com/playlist/37i9dQZF1DX5Ejj0EkURtP",
            maxTracks: 100,
            httpClient: http
        );
        Assert.Equal(PlaylistSourceKind.Spotify, p1.SourceKind);
        Assert.Equal("All Out 2010s", p1.Title);
        Assert.Equal(3, p1.Tracks.Count);
        Assert.Equal("Beauty And A Beat", p1.Tracks[0].Title);
        Assert.Equal("Justin Bieber, Nicki Minaj", p1.Tracks[0].Artist);
        Assert.DoesNotContain('\u00A0', p1.Tracks[0].Artist);
        Assert.Equal("Mike Posner, Seeb", p1.Tracks[2].Artist);
        Assert.DoesNotContain('\u00A0', p1.Tracks[2].Artist);
        Assert.Contains("https://open.spotify.com/embed/playlist/37i9dQZF1DX5Ejj0EkURtP", handler.RequestedUrls);

        var p2 = await PlaylistImporter.FetchAndParseUrlAsync(
            "https://open.spotify.com/intl-zh/playlist/37i9dQZF1DX4o1oenSJRJd?si=test",
            maxTracks: 100,
            httpClient: http
        );
        Assert.Equal(PlaylistSourceKind.Spotify, p2.SourceKind);
        Assert.Equal("All Out 2000s", p2.Title);
        Assert.Equal(2, p2.Tracks.Count);
        Assert.Equal("Gwen Stefani, Akon", p2.Tracks[1].Artist);
        Assert.DoesNotContain('\u00A0', p2.Tracks[1].Artist);

        var pEmbed = await PlaylistImporter.FetchAndParseUrlAsync(
            "https://open.spotify.com/embed/playlist/37i9dQZF1DX5Ejj0EkURtP",
            maxTracks: 100,
            httpClient: http
        );
        Assert.Equal(PlaylistSourceKind.Spotify, pEmbed.SourceKind);
        Assert.Equal(3, pEmbed.Tracks.Count);

        var pUri = await PlaylistImporter.FetchAndParseUrlAsync(
            "spotify:playlist:37i9dQZF1DX4o1oenSJRJd",
            maxTracks: 100,
            httpClient: http
        );
        Assert.Equal(PlaylistSourceKind.Spotify, pUri.SourceKind);
        Assert.Equal("All Out 2000s", pUri.Title);

        var pShort = await PlaylistImporter.FetchAndParseUrlAsync(
            "https://spotify.link/demoShortLink",
            maxTracks: 100,
            httpClient: http
        );
        Assert.Equal(PlaylistSourceKind.Spotify, pShort.SourceKind);
        Assert.Equal("All Out 2010s", pShort.Title);
        Assert.Equal(3, pShort.Tracks.Count);
    }

    [Fact]
    public async Task FetchAndParseUrlAsync_RejectsGenericHtml_AndSpaShellWithoutNextData()
    {
        var handler = new StubSpotifyHttpHandler();
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PlaylistImporter.FetchAndParseUrlAsync("https://example.com/music-page", httpClient: http));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PlaylistImporter.FetchAndParseUrlAsync(
                "https://open.spotify.com/playlist/0000000000EmptySpaShell",
                httpClient: http));

        var parsedBandSlash = PlaylistImporter.ParseTextPlaylist("AC/DC - Back In Black\nArtists/Shallow.flac");
        Assert.Equal(2, parsedBandSlash.Tracks.Count);
        Assert.Equal("AC/DC", parsedBandSlash.Tracks[0].Artist);
        Assert.Equal("Back In Black", parsedBandSlash.Tracks[0].Title);
        Assert.Null(parsedBandSlash.Tracks[0].FilePath);
        Assert.Equal("Artists/Shallow.flac", parsedBandSlash.Tracks[1].FilePath);
    }

    [Fact]
    public void PlaylistTrackMatcher_NormalizesSpotifyEditionSuffixes_AndMatchesLocalTracks()
    {
        Assert.Equal("feel so close", PlaylistTrackMatcher.NormalizeTitle("Feel So Close - Radio Edit"));
        Assert.Equal("all the stars", PlaylistTrackMatcher.NormalizeTitle("All The Stars (with SZA) - From \"Black Panther: The Album\""));
        Assert.Equal("lady marmalade", PlaylistTrackMatcher.NormalizeTitle("Lady Marmalade - From \"Moulin Rouge\" Soundtrack"));
        Assert.Equal("bohemian rhapsody", PlaylistTrackMatcher.NormalizeTitle("Bohemian Rhapsody - Remastered 2011"));
        Assert.Equal("i took a pill in ibiza seeb remix", PlaylistTrackMatcher.NormalizeTitle("I Took A Pill In Ibiza - Seeb Remix"));

        var library = new List<LocalLibraryTrackRef>
        {
            new("uid1", "Calvin Harris/18 Months/Feel So Close.flac", @"D:\Music\Calvin Harris\18 Months\Feel So Close.flac", "Feel So Close", "Calvin Harris", "18 Months", 206000, 44100),
            new("uid2", "Kendrick Lamar/Black Panther/All The Stars.flac", @"D:\Music\Kendrick Lamar\Black Panther\All The Stars.flac", "All The Stars", "Kendrick Lamar, SZA", "Black Panther", 232000, 44100),
            new("uid3", "Christina Aguilera/Moulin Rouge/Lady Marmalade.flac", @"D:\Music\Christina Aguilera\Moulin Rouge\Lady Marmalade.flac", "Lady Marmalade", "Christina Aguilera", "Moulin Rouge", 264000, 44100),
            new("uid4", "Queen/A Night at the Opera/Bohemian Rhapsody.flac", @"D:\Music\Queen\A Night at the Opera\Bohemian Rhapsody.flac", "Bohemian Rhapsody", "Queen", "A Night at the Opera", 354000, 44100),
            new("uid5", "Mike Posner/At Night Alone/I Took A Pill In Ibiza.flac", @"D:\Music\Mike Posner\At Night Alone\I Took A Pill In Ibiza.flac", "I Took A Pill In Ibiza", "Mike Posner", "At Night Alone", 280000, 44100),
        };

        var seeds = new List<ImportedTrackSeed>
        {
            new("Feel So Close - Radio Edit", "Calvin Harris"),
            new("All The Stars (with SZA) - From \"Black Panther: The Album\"", "Kendrick Lamar, SZA"),
            new("Lady Marmalade - From \"Moulin Rouge\" Soundtrack", "Christina Aguilera, Lil' Kim"),
            new("Bohemian Rhapsody - Remastered 2011", "Queen"),
            new("I Took A Pill In Ibiza - Seeb Remix", "Mike Posner, Seeb"),
        };

        var resolved = PlaylistTrackMatcher.ResolveSeeds(seeds, library);
        Assert.True(resolved[0].IsLocalMatched);
        Assert.Equal("uid1", resolved[0].MatchedTrackUid);
        Assert.True(resolved[1].IsLocalMatched);
        Assert.Equal("uid2", resolved[1].MatchedTrackUid);
        Assert.True(resolved[2].IsLocalMatched);
        Assert.Equal("uid3", resolved[2].MatchedTrackUid);
        Assert.True(resolved[3].IsLocalMatched);
        Assert.Equal("uid4", resolved[3].MatchedTrackUid);
        Assert.False(resolved[4].IsLocalMatched);
    }

    [Fact]
    public void ImporterFixes_SpotifyArtistsArray_AppleAllSubtitleLinks_CsvExportify_AndSeedPreservation()
    {
        // 1. Spotify Embed: structured artists[] must take priority over truncated subtitle
        const string spotifyHtml = """
            <!DOCTYPE html>
            <html><body><script id="__NEXT_DATA__" type="application/json">
            {
              "props":{"pageProps":{"state":{"data":{"entity":{
                "name":"DG Classical",
                "trackList":[
                  {
                    "entityType":"track",
                    "title":"Swan Lake Suite, Op. 20a: I. Scène",
                    "subtitle":"Berlin Philharmonic, Mstislav Rost...",
                    "artists":[{"name":"Berlin Philharmonic"},{"name":"Mstislav Rostropovich"}],
                    "duration":178000
                  }
                ]
              }}}}}
            }
            </script></body></html>
            """;
        var spotify = PlaylistImporter.ParseSpotifyEmbedHtml(spotifyHtml);
        Assert.Single(spotify.Tracks);
        Assert.Equal("Berlin Philharmonic, Mstislav Rostropovich", spotify.Tracks[0].Artist);

        // 2. Apple Music: subtitleLinks joins all performers instead of taking only the first
        const string appleHtml = """
            <html><body><script id="serialized-server-data" type="application/json">
            {"data":[{
              "itemKind":"trackLockup",
              "title":"Piano Concerto No. 1",
              "subtitleLinks":[{"title":"Martha Argerich"},{"title":"Charles Dutoit"}],
              "tertiaryLinks":[{"title":"The Great Concertos"}],
              "durationInMillis":1120000
            }]}
            </script></body></html>
            """;
        var apple = PlaylistImporter.ParseAppleMusicHtml(appleHtml);
        Assert.Single(apple.Tracks);
        Assert.Equal("Martha Argerich, Charles Dutoit", apple.Tracks[0].Artist);
        Assert.Equal("The Great Concertos", apple.Tracks[0].Album);

        // 3. Exportify / generic CSV import with quoted commas, escaped quotes, and semicolon-delimited artists
        const string csv = """
            Track URI,Track Name,Artist Name(s),Album Name,Track Duration (ms)
            spotify:track:1,"Piano Sonata No. 14, Op. 27 No. 2 ""Moonlight"": I. Adagio sostenuto","Ludwig van Beethoven;Alice Sara Ott","Beethoven: Sonatas",365000
            spotify:track:2,"Clair de lune","Claude Debussy;Nikolai Lugansky","Debussy, Works",302000
            """;
        var parsedCsv = PlaylistImporter.ParseTextPlaylist(csv, "Classical CSV");
        Assert.Equal("Classical CSV", parsedCsv.Title);
        Assert.Equal(2, parsedCsv.Tracks.Count);
        Assert.Equal("Piano Sonata No. 14, Op. 27 No. 2 \"Moonlight\": I. Adagio sostenuto", parsedCsv.Tracks[0].Title);
        Assert.Equal("Ludwig van Beethoven, Alice Sara Ott", parsedCsv.Tracks[0].Artist);
        Assert.Equal("Beethoven: Sonatas", parsedCsv.Tracks[0].Album);
        Assert.Equal(365000, parsedCsv.Tracks[0].DurationMs);
        Assert.Equal("Claude Debussy, Nikolai Lugansky", parsedCsv.Tracks[1].Artist);
        Assert.Equal("Debussy, Works", parsedCsv.Tracks[1].Album);

        // 4. #EXTTW-SEED: preservation round-trip, broken-path fallback, and RematchPlaylist idempotency
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_seed_preserve_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string plDir = Path.Combine(tempRoot, "Playlists");
            Directory.CreateDirectory(plDir);
            string plPath = Path.Combine(plDir, "Classical Seed.m3u8");
            File.WriteAllText(
                plPath,
                "#EXTM3U\n#PLAYLIST:Classical Seed\n#EXTINF:0,Alice Sara Ott - Piano Sonata No. 14 in C-Sharp Minor, Op. 27 No. 2 \"Moonlight\": I. Adagio sostenuto\n#EXTTW-SEED:Alice Sara Ott\tPiano Sonata No. 14 in C-Sharp Minor, Op. 27 No. 2 \"Moonlight\": I. Adagio sostenuto\t\n",
                new UTF8Encoding(false));
            // Rewrite using standard unmatched line first to verify unmatched -> matched + #EXTTW-SEED persistence
            File.WriteAllText(
                plPath,
                "#EXTM3U\n#PLAYLIST:Classical Seed\n#EXTINF:0,Alice Sara Ott - Piano Sonata No. 14 in C-Sharp Minor, Op. 27 No. 2 \"Moonlight\": I. Adagio sostenuto\n#EXTTW-UNMATCHED:Alice Sara Ott\tPiano Sonata No. 14 in C-Sharp Minor, Op. 27 No. 2 \"Moonlight\": I. Adagio sostenuto\tBeethoven Album\n",
                new UTF8Encoding(false));

            var lib = new List<LocalLibraryTrackRef>
            {
                new("u_moon", "Beethoven/Sonatas/01.flac", Path.Combine(tempRoot, "Beethoven", "Sonatas", "01.flac"),
                    "Sonata for Piano No. 14 in C-sharp minor, Op. 27 No. 2 \"Moonlight\": I. Adagio sostenuto",
                    "Arthur Rubinstein", "Beethoven Piano Sonatas", 370_000, 44100,
                    ComposersDisplay: "Ludwig van Beethoven",
                    WorkName: "Piano Sonata No. 14 in C-sharp minor, Op. 27 No. 2 \"Moonlight\"",
                    MovementName: "I. Adagio sostenuto")
            };

            var first = PlaylistStore.RematchPlaylist(plPath, lib, tempRoot);
            Assert.True(first.WasSaved);
            Assert.Equal(1, first.MatchedCount);
            string disk = File.ReadAllText(plPath, Encoding.UTF8);
            Assert.Contains("#EXTTW-SEED:Alice Sara Ott\tPiano Sonata No. 14", disk, StringComparison.Ordinal);

            // Second rematch must be strictly idempotent
            var second = PlaylistStore.RematchPlaylist(plPath, lib, tempRoot);
            Assert.False(second.WasSaved);
            Assert.Equal(1, second.MatchedCount);

            // Broken persisted path must re-resolve via preserved #EXTTW-SEED
            string brokenPath = disk.Replace("Beethoven/Sonatas/01.flac", "Moved/Other/Missing.flac", StringComparison.Ordinal);
            File.WriteAllText(plPath, brokenPath, new UTF8Encoding(false));
            var repaired = PlaylistStore.RematchPlaylist(plPath, lib, tempRoot);
            Assert.True(repaired.WasSaved);
            Assert.Equal(1, repaired.MatchedCount);
            Assert.Equal(1, repaired.PathRepairedCount);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class StubSpotifyHttpHandler : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.AbsoluteUri ?? "";
            RequestedUrls.Add(url);

            if (url == "https://open.spotify.com/embed/playlist/37i9dQZF1DX5Ejj0EkURtP")
            {
                return Task.FromResult(HtmlResponse(EmbedHtml2010s, request));
            }
            if (url == "https://open.spotify.com/embed/playlist/37i9dQZF1DX4o1oenSJRJd")
            {
                return Task.FromResult(HtmlResponse(EmbedHtml2000s, request));
            }
            if (url == "https://open.spotify.com/embed/playlist/0000000000EmptySpaShell")
            {
                return Task.FromResult(HtmlResponse("<!DOCTYPE html><html><head></head><body><script id=\"appServerConfig\">{}</script></body></html>", request));
            }
            if (url == "https://spotify.link/demoShortLink")
            {
                var redirectedReq = new HttpRequestMessage(HttpMethod.Get, "https://open.spotify.com/playlist/37i9dQZF1DX5Ejj0EkURtP?si=redir");
                return Task.FromResult(HtmlResponse("<html><body>redirected</body></html>", redirectedReq));
            }
            if (url.StartsWith("https://example.com/", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(HtmlResponse("<!DOCTYPE html><html><head><title>Some Site</title></head><body><div>not a playlist</div></body></html>", request));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage HtmlResponse(string html, HttpRequestMessage req) => new(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new StringContent(html, Encoding.UTF8, "text/html"),
        };
    }
}
