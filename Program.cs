
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TagLib;
using TagLib.Id3v2;
using File = System.IO.File;

namespace Mp3Cleaner;

internal sealed class FieldChange
{
    public string Field { get; init; } = "";
    public string OldValue { get; init; } = "";
    public string NewValue { get; init; } = "";
    public string Action { get; init; } = "Cleaned";
}

internal sealed class SongLog
{
    public string FullPath { get; init; } = "";
    public string OriginalFileName => Path.GetFileName(FullPath);
    public string RelativeFolder { get; set; } = "";
    public List<FieldChange> Changes { get; } = new();
    public string? Error { get; set; }
    public bool HasChanges => Changes.Any(c => c.Action != "Skipped");
}

internal sealed record LyricsResult(
    string? Synced,
    string? Plain,
    string Source);

internal static class Program
{
    // SETTINGS
    private const bool DryRun = false;
    private const int MaxParallelDownloads = 8;
    private const bool WriteLrcSidecarFile = true;

    private static bool OverwriteExistingSyncedLyrics = false;
    private static bool OverwriteExistingArtwork = false;

    // WEBSITE CLEANING
    private static readonly Regex SiteRegex = new(
        @"(?:https?://)?(?:www\.)?m[a@4]ss[\s_\-\.]*tamil(?:i?an)?(?:\.[a-z]{2,6})*|(?:https?://)?(?:www\.)?tamilan\.(?:com|dev|in|net|org|io)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EmptyBrackets =
        new(@"[\[\(\{]\s*[\]\)\}]", RegexOptions.Compiled);

    private static readonly Regex MultiSpace =
        new(@"\s{2,}", RegexOptions.Compiled);

    // LRC
    private static readonly Regex LrcTime = new(
        @"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]",
        RegexOptions.Compiled);

    private static readonly Regex LrcWordTag =
        new(@"<\d+:\d+(?:[.:]\d+)?>", RegexOptions.Compiled);

    private static readonly object ConsoleLock = new();

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression =
                DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mp3Cleaner/2.0");

        return client;
    }

    private static async Task Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        TagLib.Id3v2.Tag.DefaultVersion = 3;
        TagLib.Id3v2.Tag.ForceDefaultVersion = true;
        TagLib.Id3v2.Tag.DefaultEncoding = StringType.UTF16;
        TagLib.Id3v2.Tag.ForceDefaultEncoding = true;

        Console.WriteLine("========== MP3 CLEANER ==========\n");

        Console.WriteLine("1) MassTamilan cleaning");
        Console.WriteLine("2) Tamil lyrics update");
        Console.WriteLine("3) Album artwork update");
        Console.WriteLine("4) All of the above\n");

        string? choice;

        while (true)
        {
            Console.Write("Enter 1, 2, 3 or 4: ");
            choice = Console.ReadLine()?.Trim();

            if (choice is "1" or "2" or "3" or "4")
                break;
        }

        bool doClean = choice is "1" or "4";
        bool doLyrics = choice is "2" or "4";
        bool doArt = choice is "3" or "4";

        string? folder = args.Length > 0
            ? args[0].Trim('"')
            : null;

        if (string.IsNullOrWhiteSpace(folder))
        {
            Console.Write("\nEnter MP3 folder path: ");
            folder = Console.ReadLine()?.Trim().Trim('"');
        }

        if (string.IsNullOrWhiteSpace(folder) ||
            !Directory.Exists(folder))
        {
            Console.WriteLine("Folder not found.");
            return;
        }

        folder = Path.GetFullPath(folder);

        if (doLyrics)
        {
            Console.Write(
                "\nReplace existing lyrics if Tamil lyrics are found? [y/N]: ");

            string? answer =
                Console.ReadLine()?.Trim().ToLowerInvariant();

            OverwriteExistingSyncedLyrics =
                answer is "y" or "yes";
        }

        if (doArt)
        {
            Console.Write(
                "\nReplace existing artwork if verified album art is found? [y/N]: ");

            string? answer =
                Console.ReadLine()?.Trim().ToLowerInvariant();

            OverwriteExistingArtwork =
                answer is "y" or "yes";
        }

        Console.WriteLine(DryRun
            ? "\nMODE: DRY RUN\n"
            : "\nMODE: APPLY CHANGES\n");

        var started = DateTime.Now;
        var logs = new List<SongLog>();
        int scanned = 0;

        // STEP A: CLEANING
        if (doClean)
        {
            Console.WriteLine("--- Cleaning file names and tags ---");

            var files = GetMp3Files(folder);
            scanned = files.Length;

            foreach (var path in files)
            {
                var log = ProcessFile(path, folder, DryRun);

                if (log.Changes.Count > 0 || log.Error != null)
                {
                    logs.Add(log);
                    PrintConsole(log);
                }
            }
        }

        // STEP B: ARTWORK
        if (doArt)
        {
            Console.WriteLine("\n--- Updating album artwork ---");

            var files = GetMp3Files(folder);
            scanned = Math.Max(scanned, files.Length);

            var bag = new ConcurrentBag<SongLog>();
            int done = 0;

            await Parallel.ForEachAsync(
                files,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxParallelDownloads
                },
                async (path, ct) =>
                {
                    var log = await ProcessArtworkAsync(
                        path, folder, ct);

                    bag.Add(log);

                    int n = Interlocked.Increment(ref done);

                    PrintProgress(log, n, files.Length, "ART");
                });

            logs.AddRange(
                bag.Where(l => l.HasChanges || l.Error != null)
                   .OrderBy(l => l.FullPath,
                       StringComparer.OrdinalIgnoreCase));
        }

        // STEP C: TAMIL LYRICS
        if (doLyrics)
        {
            Console.WriteLine("\n--- Searching Tamil lyrics ---");

            var files = GetMp3Files(folder);
            scanned = Math.Max(scanned, files.Length);

            var bag = new ConcurrentBag<SongLog>();
            int done = 0;

            await Parallel.ForEachAsync(
                files,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxParallelDownloads
                },
                async (path, ct) =>
                {
                    var log = await ProcessLyricsAsync(
                        path, folder, ct);

                    bag.Add(log);

                    int n = Interlocked.Increment(ref done);

                    PrintProgress(log, n, files.Length, "LRC");
                });

            logs.AddRange(
                bag.Where(l => l.HasChanges || l.Error != null)
                   .OrderBy(l => l.FullPath,
                       StringComparer.OrdinalIgnoreCase));
        }

        var duration = DateTime.Now - started;

        string reportPath = WriteHtmlReport(
            logs, folder, scanned, DryRun,
            started, duration);

        int changed = logs.Count(
            l => l.HasChanges && l.Error == null);

        int errors = logs.Count(l => l.Error != null);

        Console.WriteLine("\n========== SUMMARY ==========");
        Console.WriteLine($"Files scanned : {scanned}");
        Console.WriteLine($"Files changed : {changed}");
        Console.WriteLine($"Errors        : {errors}");
        Console.WriteLine($"Time          : {duration.TotalSeconds:0.0}s");
        Console.WriteLine($"Report        : {reportPath}");

        Console.Write("\nOpen HTML report? [Y/n]: ");

        string? open = Console.ReadLine()?.Trim().ToLowerInvariant();

        if (open != "n" && open != "no")
        {
            try
            {
                Process.Start(new ProcessStartInfo(reportPath)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
            }
        }

        Console.WriteLine("\nDone.");
    }

    private static string[] GetMp3Files(string folder) =>
        Directory.GetFiles(
            folder, "*.mp3", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    // ============================================================
    // TAMIL LANGUAGE VALIDATION
    // ============================================================

    private static bool IsTamilLyrics(string? lyrics)
    {
        if (string.IsNullOrWhiteSpace(lyrics))
            return false;

        int tamilLetters = 0;
        int allLetters = 0;

        foreach (char c in lyrics)
        {
            if (!char.IsLetter(c))
                continue;

            allLetters++;

            if (c >= '\u0B80' && c <= '\u0BFF')
                tamilLetters++;
        }

        if (allLetters == 0)
            return false;

        double ratio = (double)tamilLetters / allLetters;

        // Conservative Tamil-script validation.
        return tamilLetters >= 25 && ratio >= 0.35;
    }

    // ============================================================
    // ARTWORK
    // ============================================================

    [Obsolete]
    private static async Task<SongLog> ProcessArtworkAsync(
        string path,
        string rootFolder,
        CancellationToken ct)
    {
        var song = new SongLog
        {
            FullPath = path,
            RelativeFolder = Path.GetRelativePath(
                rootFolder, Path.GetDirectoryName(path)!)
        };

        try
        {
            using var mp3 = TagLib.File.Create(path);
            var tag = mp3.Tag;

            if (tag.Pictures.Length > 0 &&
                !OverwriteExistingArtwork)
            {
                AddChange(
                    song, "Artwork", "",
                    "Skipped - existing artwork preserved.",
                    "Skipped");

                return song;
            }

            string album = SearchTitle(tag.Album ?? "");

            string rawArtist =
                tag.FirstAlbumArtist ??
                tag.FirstPerformer ?? "";

            string artist = FirstArtist(rawArtist);

            string title = SearchTitle(
                tag.Title ??
                Path.GetFileNameWithoutExtension(path));

            var artResult = await FindArtworkUrlAsync(
                album, artist, title, ct);

            if (artResult.Url == null)
            {
                AddChange(
                    song,
                    "Artwork",
                    "",
                    $"No verified album cover found for {album} - {artist}. Existing default artist thumbnail preserved.",
                    "Skipped");

                return song;
            }

            byte[]? imageBytes =
                await DownloadBytesAsync(artResult.Url, ct);

            if (imageBytes == null || imageBytes.Length == 0)
            {
                AddChange(
                    song, "Artwork", "",
                    "Image download failed. Existing artwork preserved.",
                    "Skipped");

                return song;
            }

            if (!DryRun)
            {
                var picture =
                    new AttachedPictureFrame
                    {
                        Type = PictureType.FrontCover,
                        Description = "Album Cover",
                        MimeType = "image/jpeg",
                        Data = new ByteVector(imageBytes)
                    };

                mp3.Tag.Pictures = new IPicture[] { picture };
                mp3.Save();
            }

            AddChange(
                song,
                "Artwork",
                "",
                $"Verified album artwork embedded. Album: {album}, Artist: {artist}, Source: {artResult.Source}",
                "Added");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            song.Error = ex.Message;
        }

        return song;
    }

    private static string NormalizeArtworkName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        return Regex.Replace(
            value.ToLowerInvariant(),
            @"[^\p{L}\p{N}]",
            "");
    }

    private static async Task<(string? Url, string Type, string Source)>
        FindArtworkUrlAsync(
            string album,
            string artist,
            string title,
            CancellationToken ct)
    {
        // Never use a random song's artwork as an album cover.
        if (string.IsNullOrWhiteSpace(album) ||
            string.IsNullOrWhiteSpace(artist))
        {
            return (null, "", "");
        }

        string query = $"{album} {artist}";

        string url =
            "https://itunes.apple.com/search?term=" +
            Uri.EscapeDataString(query) +
            "&entity=album&limit=25";

        using var doc = await GetJsonAsync(url, ct);

        if (doc == null ||
            !doc.RootElement.TryGetProperty(
                "results", out var results) ||
            results.ValueKind != JsonValueKind.Array)
        {
            return (null, "", "");
        }

        string expectedAlbum =
            NormalizeArtworkName(album);

        string expectedArtist =
            NormalizeArtworkName(artist);

        foreach (var item in results.EnumerateArray())
        {
            string foundAlbum = NormalizeArtworkName(
                GetString(item, "collectionName"));

            string foundArtist = NormalizeArtworkName(
                GetString(item, "artistName"));

            string artworkUrl =
                GetString(item, "artworkUrl100");

            if (string.IsNullOrWhiteSpace(artworkUrl))
                continue;

            // Both album and artist must match.
            if (foundAlbum != expectedAlbum)
                continue;

            if (foundArtist != expectedArtist)
                continue;

            artworkUrl = artworkUrl
                .Replace("100x100bb.jpg", "600x600bb.jpg")
                .Replace("100x100bb.png", "600x600bb.png");

            return (
                artworkUrl,
                "Verified Album Cover",
                "iTunes");
        }

        // No verified cover: leave the current thumbnail untouched.
        return (null, "", "");
    }

    private static async Task<byte[]?> DownloadBytesAsync(
        string url,
        CancellationToken ct)
    {
        try
        {
            using var request =
                new HttpRequestMessage(HttpMethod.Get, url);

            using var response =
                await Http.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
                return null;

            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    // ============================================================
    // LYRICS
    // ============================================================

    private static async Task<SongLog> ProcessLyricsAsync(
        string path,
        string rootFolder,
        CancellationToken ct)
    {
        var song = new SongLog
        {
            FullPath = path,
            RelativeFolder = Path.GetRelativePath(
                rootFolder, Path.GetDirectoryName(path)!)
        };

        try
        {
            using var mp3 = TagLib.File.Create(path);

            var tag = mp3.Tag;

            var id3 = mp3.GetTag(
                TagTypes.Id3v2, true)
                as TagLib.Id3v2.Tag;

            var existingFrames =
                id3?.GetFrames<SynchronisedLyricsFrame>()
                   .ToList()
                ?? new List<SynchronisedLyricsFrame>();

            bool hasExistingSynced =
                existingFrames.Any(f =>
                    f.Text != null &&
                    f.Text.Count(t =>
                        !string.IsNullOrWhiteSpace(t.Text)) >= 3);

            bool hasExistingPlain =
                !string.IsNullOrWhiteSpace(tag.Lyrics);

            if (!OverwriteExistingSyncedLyrics &&
                (hasExistingSynced || hasExistingPlain))
            {
                AddChange(
                    song,
                    "Lyrics",
                    "",
                    "Skipped - existing lyrics preserved.",
                    "Skipped");

                return song;
            }

            string rawTitle = tag.Title ?? "";

            string rawArtist =
                tag.FirstPerformer ??
                tag.FirstAlbumArtist ?? "";

            string fileNoExt =
                Path.GetFileNameWithoutExtension(path);

            if (string.IsNullOrWhiteSpace(rawTitle))
            {
                var parts = fileNoExt.Split(
                    " - ", 2, StringSplitOptions.TrimEntries);

                if (parts.Length == 2)
                {
                    if (string.IsNullOrWhiteSpace(rawArtist))
                        rawArtist = parts[0];

                    rawTitle = parts[1];
                }
                else
                {
                    rawTitle = fileNoExt
                        .Replace('_', ' ')
                        .Replace('-', ' ');
                }
            }

            string title = SearchTitle(rawTitle);
            string artist = FirstArtist(rawArtist);
            string album = SearchTitle(tag.Album ?? "");

            double seconds =
                mp3.Properties.Duration.TotalSeconds;

            if (title.Length == 0)
            {
                AddChange(
                    song, "Lyrics", "",
                    "No song title found.",
                    "Skipped");

                return song;
            }

            var result = await FindLyricsAsync(
                rawTitle, title, artist, album, seconds, ct);

            if (result == null)
            {
                AddChange(
                    song,
                    "Lyrics",
                    "",
                    $"No verified Tamil lyrics found for {title}. Existing lyrics preserved.",
                    "Skipped");

                return song;
            }

            // Validate again before writing.
            bool syncedIsTamil = IsTamilLyrics(result.Synced);
            bool plainIsTamil = IsTamilLyrics(result.Plain);

            string? validSynced =
                syncedIsTamil ? result.Synced : null;

            string? validPlain =
                plainIsTamil ? result.Plain : null;

            if (validSynced == null && validPlain == null)
            {
                AddChange(
                    song,
                    "Lyrics",
                    "",
                    "Rejected non-Tamil lyrics. Existing lyrics preserved.",
                    "Skipped");

                return song;
            }

            List<SynchedText> lines =
                validSynced == null
                    ? new List<SynchedText>()
                    : ParseLrc(validSynced);

            string plain = validPlain ??
                string.Join("\n", lines.Select(l => l.Text));

            if (string.IsNullOrWhiteSpace(plain) ||
                !IsTamilLyrics(plain))
            {
                AddChange(
                    song,
                    "Lyrics",
                    "",
                    "Tamil lyrics validation failed. Existing lyrics preserved.",
                    "Skipped");

                return song;
            }

            if (!DryRun)
            {
                // Remove old synced lyrics only after a valid
                // Tamil replacement has been found.
                if (id3 != null)
                {
                    foreach (var old in id3
                        .GetFrames<SynchronisedLyricsFrame>()
                        .ToList())
                    {
                        id3.RemoveFrame(old);
                    }

                    if (lines.Count > 0)
                    {
                        var sylt =
                            new SynchronisedLyricsFrame(
                                "Lyrics",
                                "tam",
                                SynchedTextType.Lyrics)
                            {
                                Format =
                                    TimestampFormat.AbsoluteMilliseconds,

                                Text = lines.ToArray()
                            };

                        id3.AddFrame(sylt);
                    }
                }

                tag.Lyrics = plain;

                mp3.Save();

                if (WriteLrcSidecarFile &&
                    !string.IsNullOrWhiteSpace(validSynced))
                {
                    File.WriteAllText(
                        Path.ChangeExtension(path, ".lrc"),
                        validSynced,
                        new UTF8Encoding(true));
                }
            }

            string summary = lines.Count == 0
                ? $"Tamil plain lyrics [{result.Source}]"
                : $"Tamil synced lyrics ({lines.Count} lines) [{result.Source}]";

            AddChange(
                song, "Lyrics", "", summary, "Added");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            song.Error = ex.Message;
        }

        return song;
    }

    // Search every provider and accept Tamil results only.
    private static async Task<LyricsResult?> FindLyricsAsync(
        string rawTitle,
        string title,
        string artist,
        string album,
        double seconds,
        CancellationToken ct)
    {
        var titles = TitleVariants(rawTitle, title);

        if (titles.Count == 0)
            return null;

        var lr = await Safe(
            () => LrclibAsync(
                titles, artist, album, seconds, ct),
            ct);

        if (lr != null)
        {
            if (IsTamilLyrics(lr.Synced))
                return lr;

            if (IsTamilLyrics(lr.Plain))
                return new LyricsResult(
                    null, lr.Plain, lr.Source);
        }

        var results = await Task.WhenAll(
            Safe(() => NetEaseAsync(
                titles, artist, seconds, ct), ct),

            Safe(() => KugouAsync(
                titles, artist, seconds, ct), ct),

            Safe(() => QqMusicAsync(
                titles, artist, seconds, ct), ct)
        );

        // Prefer synced Tamil lyrics.
        foreach (var result in results)
        {
            if (result != null &&
                IsTamilLyrics(result.Synced))
            {
                return result;
            }
        }

        // Otherwise use plain Tamil lyrics.
        foreach (var result in results)
        {
            if (result != null &&
                IsTamilLyrics(result.Plain))
            {
                return new LyricsResult(
                    null, result.Plain, result.Source);
            }
        }

        return null;
    }

    private static async Task<LyricsResult?> Safe(
        Func<Task<LyricsResult?>> action,
        CancellationToken ct)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
            when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    // ============================================================
    // LRCLIB
    // ============================================================

    private static async Task<LyricsResult?> LrclibAsync(
        List<string> titles,
        string artist,
        string album,
        double seconds,
        CancellationToken ct)
    {
        var urls = new List<string>();

        foreach (string title in titles)
        {
            if (!string.IsNullOrWhiteSpace(artist))
            {
                urls.Add(
                    "https://lrclib.net/api/search?track_name=" +
                    Uri.EscapeDataString(title) +
                    "&artist_name=" +
                    Uri.EscapeDataString(artist));
            }

            urls.Add(
                "https://lrclib.net/api/search?track_name=" +
                Uri.EscapeDataString(title));
        }

        var found = await Task.WhenAll(
            urls.Distinct().Select(async url =>
            {
                using var doc =
                    await GetJsonAsync(url, ct);

                if (doc == null ||
                    doc.RootElement.ValueKind !=
                    JsonValueKind.Array)
                {
                    return null;
                }

                JsonElement? best = null;
                double bestScore = double.MinValue;

                foreach (var item in
                    doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty(
                        "instrumental", out var instrumental) &&
                        instrumental.ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    string synced =
                        GetString(item, "syncedLyrics");

                    string plain =
                        GetString(item, "plainLyrics");

                    if (synced.Length == 0 &&
                        plain.Length == 0)
                    {
                        continue;
                    }

                    double score = 0;

                    if (IsTamilLyrics(synced))
                        score += 100;

                    if (IsTamilLyrics(plain))
                        score += 50;

                    if (seconds > 0 &&
                        item.TryGetProperty(
                            "duration", out var duration) &&
                        duration.ValueKind == JsonValueKind.Number)
                    {
                        double diff = Math.Abs(
                            duration.GetDouble() - seconds);

                        if (diff > 8)
                            continue;

                        score += 50 - diff * 5;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = item;
                    }
                }

                return best.HasValue &&
                       bestScore > 0
                    ? FromLrclib(best.Value)
                    : null;
            }));

        // Prefer Tamil synced lyrics.
        foreach (var result in found)
        {
            if (result != null &&
                IsTamilLyrics(result.Synced))
            {
                return result;
            }
        }

        // Then Tamil plain lyrics.
        foreach (var result in found)
        {
            if (result != null &&
                IsTamilLyrics(result.Plain))
            {
                return new LyricsResult(
                    null, result.Plain, result.Source);
            }
        }

        return null;
    }

    private static LyricsResult FromLrclib(JsonElement item)
    {
        string synced = GetString(item, "syncedLyrics");
        string plain = GetString(item, "plainLyrics");

        return new LyricsResult(
            synced.Length > 0 ? synced : null,
            plain.Length > 0 ? plain : null,
            "LRCLIB");
    }

    // These three providers were stubs in the source supplied.
    // Restore your original implementations to enable them.

    private static Task<LyricsResult?> NetEaseAsync(
        List<string> titles,
        string artist,
        double seconds,
        CancellationToken ct)
        => Task.FromResult<LyricsResult?>(null);

    private static Task<LyricsResult?> KugouAsync(
        List<string> titles,
        string artist,
        double seconds,
        CancellationToken ct)
        => Task.FromResult<LyricsResult?>(null);

    private static Task<LyricsResult?> QqMusicAsync(
        List<string> titles,
        string artist,
        double seconds,
        CancellationToken ct)
        => Task.FromResult<LyricsResult?>(null);

    // ============================================================
    // LRC PARSING
    // ============================================================

    private static List<SynchedText> ParseLrc(string lrc)
    {
        var list = new List<SynchedText>();

        foreach (string rawLine in
            lrc.Replace("\r\n", "\n").Split('\n'))
        {
            var matches = LrcTime.Matches(rawLine);

            if (matches.Count == 0)
                continue;

            string text = LrcWordTag.Replace(
                LrcTime.Replace(rawLine, ""), "")
                .Trim();

            foreach (Match match in matches)
            {
                long minutes =
                    long.Parse(match.Groups[1].Value);

                long seconds =
                    long.Parse(match.Groups[2].Value);

                string fraction = match.Groups[3].Value;

                long milliseconds = 0;

                if (fraction.Length > 0)
                {
                    milliseconds = long.Parse(
                        fraction.PadRight(3, '0')[..3]);
                }

                long total =
                    (minutes * 60 + seconds) * 1000 +
                    milliseconds;

                list.Add(new SynchedText(total, text));
            }
        }

        return list.OrderBy(l => l.Time).ToList();
    }

    // ============================================================
    // CLEANING
    // ============================================================

    private static SongLog ProcessFile(
        string path,
        string rootFolder,
        bool dryRun)
    {
        var song = new SongLog
        {
            FullPath = path,
            RelativeFolder = Path.GetRelativePath(
                rootFolder, Path.GetDirectoryName(path)!)
        };

        try
        {
            using (var mp3 = TagLib.File.Create(path))
            {
                bool changed = CleanTags(mp3, song);

                if (changed && !dryRun)
                    mp3.Save();
            }

            string dir = Path.GetDirectoryName(path)!;

            string oldName =
                Path.GetFileNameWithoutExtension(path);

            string newName = Clean(oldName);

            if (string.IsNullOrWhiteSpace(newName))
                newName = oldName;

            if (!string.Equals(
                oldName, newName, StringComparison.Ordinal))
            {
                string newPath =
                    Path.Combine(dir, newName + ".mp3");

                int index = 1;

                while (File.Exists(newPath) &&
                       !string.Equals(
                           newPath, path,
                           StringComparison.OrdinalIgnoreCase))
                {
                    newPath = Path.Combine(
                        dir, $"{newName} ({index++}).mp3");
                }

                song.Changes.Add(new FieldChange
                {
                    Field = "File Name",
                    OldValue = Path.GetFileName(path),
                    NewValue = Path.GetFileName(newPath),
                    Action = "Renamed"
                });

                if (!dryRun)
                    File.Move(path, newPath);
            }
        }
        catch (Exception ex)
        {
            song.Error = ex.Message;
        }

        return song;
    }

    private static bool CleanTags(
        TagLib.File mp3,
        SongLog song)
    {
        bool changed = false;

        foreach (var type in new[]
        {
            TagTypes.Id3v2,
            TagTypes.Id3v1,
            TagTypes.Ape
        })
        {
            var tag = mp3.GetTag(type, false);

            if (tag == null)
                continue;

            string prefix =
                type == TagTypes.Id3v2
                    ? ""
                    : $"[{type}] ";

            changed |= FixText(
                tag.Title, v => tag.Title = v,
                prefix + "Title", song);

            changed |= FixText(
                tag.Album, v => tag.Album = v,
                prefix + "Album", song);

            changed |= FixText(
                tag.Comment, v => tag.Comment = v,
                prefix + "Comment", song);

            changed |= FixArray(
                tag.Performers, v => tag.Performers = v,
                prefix + "Artist", song);
        }

        return changed;
    }

    private static bool FixText(
        string? current,
        Action<string?> setter,
        string label,
        SongLog song)
    {
        if (string.IsNullOrEmpty(current) ||
            !SiteRegex.IsMatch(current))
            return false;

        string cleaned = Clean(current);

        setter(cleaned.Length == 0 ? null : cleaned);

        AddChange(
            song, label, current, cleaned,
            cleaned.Length == 0 ? "Removed" : "Cleaned");

        return true;
    }

    private static bool FixArray(
        string[]? current,
        Action<string[]> setter,
        string label,
        SongLog song)
    {
        if (current == null ||
            current.Length == 0 ||
            !current.Any(s => SiteRegex.IsMatch(s ?? "")))
            return false;

        var cleaned = current
            .Select(Clean)
            .Where(s => s.Length > 0)
            .ToArray();

        setter(cleaned);

        AddChange(
            song, label,
            string.Join("; ", current),
            string.Join("; ", cleaned),
            cleaned.Length == 0 ? "Removed" : "Cleaned");

        return true;
    }

    private static string Clean(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        string s = SiteRegex.Replace(input, "");

        s = EmptyBrackets.Replace(s, "");

        s = MultiSpace.Replace(s, " ");

        return s.Trim(
            ' ', '-', '_', '|', '~', ':', ',',
            '\t', '\r', '\n');
    }

    // ============================================================
    // SEARCH HELPERS
    // ============================================================

    private static string SearchTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        string s = Clean(raw);

        s = Regex.Replace(
            s, @"\s*[\(\[][^)\]]*[\)\]]", "");

        s = Regex.Replace(
            s,
            @"\s*-\s*(from|feat|ft)\b.*$",
            "",
            RegexOptions.IgnoreCase);

        return MultiSpace.Replace(s, " ").Trim();
    }

    private static string FirstArtist(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        return Regex.Split(
            Clean(raw),
            @"\s*[,;&/]\s*|\s+feat\.?\s+|\s+ft\.?\s+",
            RegexOptions.IgnoreCase)[0].Trim();
    }

    private static List<string> TitleVariants(
        string rawTitle,
        string cleanedTitle)
    {
        var list = new List<string>();

        void Add(string? value)
        {
            value = MultiSpace.Replace(
                (value ?? "").Trim(), " ");

            if (value.Length > 1 &&
                !list.Contains(
                    value, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(value);
            }
        }

        Add(cleanedTitle);
        Add(Clean(rawTitle));

        Add(Regex.Replace(
            cleanedTitle, @"\s*[-–:|].*$", ""));

        return list;
    }

    // ============================================================
    // HTTP / JSON
    // ============================================================

    private static string GetString(
        JsonElement element,
        string name)
    {
        return element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static async Task<JsonDocument?> GetJsonAsync(
        string url,
        CancellationToken ct)
    {
        try
        {
            using var request =
                new HttpRequestMessage(HttpMethod.Get, url);

            using var response =
                await Http.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
                return null;

            string body =
                await response.Content.ReadAsStringAsync(ct);

            return JsonDocument.Parse(body);
        }
        catch (OperationCanceledException)
            when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    // ============================================================
    // LOGGING
    // ============================================================

    private static void AddChange(
        SongLog song,
        string field,
        string oldValue,
        string newValue,
        string action)
    {
        song.Changes.Add(new FieldChange
        {
            Field = field,
            OldValue = oldValue,
            NewValue = newValue,
            Action = action
        });
    }

    private static void PrintConsole(SongLog song)
    {
        Console.WriteLine(
            $"[{(song.Error != null ? "ERROR" : "OK")}] {song.OriginalFileName}");

        if (song.Error != null)
            Console.WriteLine($"    {song.Error}");

        foreach (var change in song.Changes)
        {
            Console.WriteLine(
                $"    {change.Field}: {Short(change.OldValue)} -> {Short(change.NewValue)}");
        }
    }

    private static void PrintProgress(
        SongLog song,
        int number,
        int total,
        string prefix)
    {
        string status;
        string detail = "";

        if (song.Error != null)
        {
            status = "ERROR";
            detail = song.Error;
        }
        else
        {
            var change = song.Changes.FirstOrDefault();

            if (change == null)
                status = "SKIP";
            else if (change.Action == "Added")
                status = "ADDED";
            else
            {
                status = "SKIP";
                detail = change.NewValue;
            }
        }

        lock (ConsoleLock)
        {
            Console.WriteLine(
                $"[{number}/{total}] [{prefix}] [{status}] {song.OriginalFileName}");

            if (!string.IsNullOrWhiteSpace(detail))
                Console.WriteLine($"    {detail}");
        }
    }

    private static string Short(string value) =>
        value.Length <= 60 ? value : value[..57] + "...";

    // ============================================================
    // HTML REPORT
    // ============================================================

    private static string WriteHtmlReport(
        List<SongLog> logs,
        string folder,
        int scanned,
        bool dryRun,
        DateTime started,
        TimeSpan duration)
    {
        string fileName =
            $"MP3_Log_{started:yyyyMMdd_HHmmss}.html";

        string reportPath =
            Path.Combine(folder, fileName);

        var sb = new StringBuilder();

        sb.AppendLine("""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>MP3 Cleaner Report</title>
            <style>
            body{font-family:Arial,sans-serif;margin:30px;background:#f5f5f5;color:#222}
            h1{color:#333}
            .summary{background:white;padding:18px;border-radius:8px;margin-bottom:20px}
            .song{background:white;padding:15px;margin:12px 0;border-radius:8px}
            .error{color:#c00}
            .added{color:#16803c}
            .skipped{color:#777}
            li{margin:7px 0}
            </style>
            </head>
            <body>
            """);

        sb.AppendLine(
            $"<h1>MP3 Cleaner Report</h1>");

        sb.AppendLine("<div class='summary'>");

        sb.AppendLine($"<p>Scanned: {scanned}</p>");
        sb.AppendLine($"<p>Changed: {logs.Count(l => l.HasChanges)}</p>");
        sb.AppendLine($"<p>Errors: {logs.Count(l => l.Error != null)}</p>");
        sb.AppendLine($"<p>Duration: {duration.TotalSeconds:0.0} seconds</p>");
        sb.AppendLine($"<p>Mode: {(dryRun ? "DRY RUN" : "APPLY CHANGES")}</p>");

        sb.AppendLine("</div>");

        foreach (var log in logs)
        {
            sb.AppendLine("<div class='song'>");

            sb.AppendLine(
                $"<h3>{WebUtility.HtmlEncode(log.OriginalFileName)}</h3>");

            if (log.Error != null)
            {
                sb.AppendLine(
                    $"<p class='error'>ERROR: {WebUtility.HtmlEncode(log.Error)}</p>");
            }

            foreach (var change in log.Changes)
            {
                string css = change.Action switch
                {
                    "Added" or "Cleaned" or "Renamed" =>
                        "added",
                    "Skipped" => "skipped",
                    _ => ""
                };

                sb.AppendLine(
                    $"<p class='{css}'><b>{WebUtility.HtmlEncode(change.Field)}</b>: " +
                    $"{WebUtility.HtmlEncode(change.Action)} - " +
                    $"{WebUtility.HtmlEncode(change.NewValue)}</p>");
            }

            sb.AppendLine("</div>");
        }

        sb.AppendLine("</body></html>");

        File.WriteAllText(
            reportPath,
            sb.ToString(),
            new UTF8Encoding(true));

        return reportPath;
    }
}
