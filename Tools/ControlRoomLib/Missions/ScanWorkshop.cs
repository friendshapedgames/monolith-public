using System.Text;
using ControlRoomLib.Core;
using ControlRoomLib.Workshop;
using CsvHelper;
using CsvHelper.Configuration;
using JetBrains.Annotations;

namespace ControlRoomLib.Missions;

/// <summary>
///     Unpacks and scans every downloaded workshop item that hasn't been scanned at its current version, and writes a
///     CSV of everything suspicious to Local/WorkshopScan/reports. Uses no network and no credentials, and only touches
///     Local/WorkshopScan, so it can be moved into a sandbox later without code changes. Never bans anything.
///     Usage: scanworkshop [--rescan-all]
/// </summary>
[UsedImplicitly]
public class ScanWorkshop : Mission
{
    private const string RescanAllFlag = "--rescan-all";

    public ScanWorkshop(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public override async Task Run()
    {
        var rescanAll = MissionArgs.Any(arg => arg.Equals(RescanAllFlag, StringComparison.OrdinalIgnoreCase));
        var downloads = WorkshopStorage.LoadDownloads();
        var scans = WorkshopStorage.LoadScans();

        var rows = new List<ReportRow>();
        var scannedItems = new List<(ulong Id, string Title, FileVerdict Worst)>();
        var skipped = 0;

        foreach (var (id, download) in downloads.OrderBy(pair => pair.Key))
        {
            var contentPath = WorkshopStorage.ItemContentPath(id);
            if (download.Banned || !Directory.Exists(contentPath))
            {
                continue;
            }

            scans.TryGetValue(id, out var scan);
            if (!rescanAll && scan?.Version == download.Version)
            {
                skipped++;
                continue;
            }

            scan ??= new ScanRecord();
            scans[id] = scan;

            var metadata = WorkshopStorage.LoadItemMetadata(id);
            var findings = ScanItem(contentPath, download.Version, scan, scans);
            var worst = findings.Count == 0 ? FileVerdict.Allowed : findings.Max(finding => finding.Verdict);

            scan.Version = download.Version;
            scan.ScannedAtUtc = DateTime.UtcNow;
            scan.WorstVerdict = worst;
            WorkshopStorage.SaveScans(scans);

            scannedItems.Add((id, metadata?.Title ?? "", worst));
            foreach (var finding in findings.Where(finding => finding.Verdict != FileVerdict.Allowed)
                         .OrderByDescending(finding => finding.Verdict)
                         .ThenBy(finding => finding.RelativePath, StringComparer.Ordinal))
            {
                rows.Add(new ReportRow(id, metadata, finding));
            }
        }

        Directory.CreateDirectory(WorkshopStorage.ReportsPath);
        var reportPath = Path.Join(WorkshopStorage.ReportsPath, $"scan_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        await WriteReport(reportPath, rows);

        await OutPipe.LogMessage($"Scanned {scannedItems.Count} items, skipped {skipped} already scanned");
        foreach (var verdict in Enum.GetValues<FileVerdict>().Reverse())
        {
            var count = scannedItems.Count(item => item.Worst == verdict);
            await OutPipe.LogMessage($"  {VerdictName(verdict),-12} {count} items");
        }

        foreach (var item in scannedItems.Where(item => item.Worst >= FileVerdict.ReviewHigh)
                     .OrderByDescending(item => item.Worst))
        {
            await OutPipe.LogMessage($"  [{VerdictName(item.Worst)}] {item.Id} {item.Title}");
        }

        await OutPipe.LogMessage($"Report ({rows.Count} flagged files): {reportPath}");
    }

    private static List<FileFinding> ScanItem(string contentPath, string version, ScanRecord scan,
        Dictionary<ulong, ScanRecord> allScans)
    {
        // Folders we extracted on an earlier scan of this same content are ours to delete; anything else is the mod's
        if (scan.ExtractionVersion == version)
        {
            foreach (var extracted in scan.ExtractedDirectories)
            {
                var path = Path.GetFullPath(Path.Join(contentPath, extracted));
                if (path.StartsWith(contentPath + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                    Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
        }

        scan.ExtractionVersion = version;
        scan.ExtractedDirectories.Clear();

        var findings = new List<FileFinding>();
        var originalFiles = EnumerateFiles(contentPath);

        foreach (var file in originalFiles)
        {
            var relativePath = RelativePath(contentPath, file);
            var finding = WorkshopFileClassifier.Classify(file, relativePath, false);

            if (relativePath.EndsWith(".pck", StringComparison.OrdinalIgnoreCase))
            {
                finding = UnpackAndScan(contentPath, file, relativePath, finding, scan, allScans, findings);
            }

            findings.Add(finding);
        }

        return findings;
    }

    private static FileFinding UnpackAndScan(string contentPath, string pckPath, string relativePath,
        FileFinding pckFinding, ScanRecord scan, Dictionary<ulong, ScanRecord> allScans, List<FileFinding> findings)
    {
        if (pckFinding.Verdict == FileVerdict.Bad)
        {
            // e.g. an executable named .pck; don't try to parse it
            return pckFinding;
        }

        var outputPath = pckPath + WorkshopStorage.PckContentSuffix;
        var outputRelative = relativePath + WorkshopStorage.PckContentSuffix;

        if (Directory.Exists(outputPath) || File.Exists(outputPath))
        {
            // Its files were already scanned as ordinary files
            return pckFinding with
            {
                Verdict = FileVerdict.Bad,
                Reason = $"mod ships its own {Path.GetFileName(outputPath)} next to the PCK (clashes with scanner output); PCK not unpacked"
            };
        }

        // Record the folder before creating it, so an interrupted scan still knows it's ours
        scan.ExtractedDirectories.Add(outputRelative);
        WorkshopStorage.SaveScans(allScans);

        List<PckEntry> entries;
        try
        {
            entries = PckReader.Extract(pckPath, outputPath);
        }
        catch (PckReadException exception)
        {
            return pckFinding with { Verdict = FileVerdict.Bad, Reason = $"PCK couldn't be unpacked: {exception.Message}" };
        }

        foreach (var entry in entries)
        {
            var entryRelative = $"{outputRelative}/{entry.Path}";
            if (entry.Encrypted)
            {
                findings.Add(new FileFinding(entryRelative, FileVerdict.Bad, "encrypted inside the PCK, not inspected"));
            }
            else if (entry.Removal)
            {
                findings.Add(new FileFinding(entryRelative, FileVerdict.ReviewHigh,
                    "PCK removal entry: deletes this game file when loaded"));
            }
        }

        foreach (var file in EnumerateFiles(outputPath))
        {
            findings.Add(WorkshopFileClassifier.Classify(file, RelativePath(contentPath, file), true));
        }

        return pckFinding;
    }

    private static List<string> EnumerateFiles(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            // Don't follow symlinks out of the item folder
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        return Directory.EnumerateFiles(directory, "*", options).OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    private static string RelativePath(string root, string path)
    {
        return Path.GetRelativePath(root, path).Replace('\\', '/');
    }

    private static string VerdictName(FileVerdict verdict)
    {
        return verdict switch
        {
            FileVerdict.Allowed => "allowed",
            FileVerdict.ReviewLow => "review-low",
            FileVerdict.ReviewHigh => "review-high",
            FileVerdict.Bad => "BAD",
            _ => verdict.ToString()
        };
    }

    private static async Task WriteReport(string path, List<ReportRow> rows)
    {
        await using var writer = new StreamWriter(path, false, new UTF8Encoding());
        // Titles and paths come from uploaders: escape anything a spreadsheet app would run as a formula
        var configuration = ControlRoomConstants.DefaultCsvConfiguration() with
        {
            InjectionOptions = InjectionOptions.Escape
        };
        await using var csv = new CsvWriter(writer, configuration);

        foreach (var header in new[]
                 {
                     "item_id", "item_title", "author_steamid", "author_profile", "workshop_link", "file_path",
                     "verdict", "reason"
                 })
        {
            csv.WriteField(header);
        }

        await csv.NextRecordAsync();

        foreach (var row in rows)
        {
            csv.WriteField(row.Id.ToString());
            csv.WriteField(row.Metadata?.Title ?? "");
            csv.WriteField(row.Metadata?.CreatorSteamId.ToString() ?? "");
            csv.WriteField(WorkshopStorage.ProfileLink(row.Metadata?.CreatorSteamId ?? 0));
            csv.WriteField(WorkshopStorage.WorkshopLink(row.Id));
            csv.WriteField(row.Finding.RelativePath);
            csv.WriteField(VerdictName(row.Finding.Verdict));
            csv.WriteField(row.Finding.Reason);
            await csv.NextRecordAsync();
        }
    }

    private readonly record struct ReportRow(ulong Id, WorkshopItemMetadata? Metadata, FileFinding Finding);
}
