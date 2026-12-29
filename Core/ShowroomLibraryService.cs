using System.IO;
using System.Text.RegularExpressions;

namespace PBShowroomStudio.Core;

public sealed class ShowroomLibraryEntry
{
    public string FullPath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public int SlotId { get; init; } = -1;
    public string ThemeName { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string RefTexturePath { get; init; } = string.Empty;
    public bool HasRefTexture => !string.IsNullOrEmpty(RefTexturePath) && File.Exists(RefTexturePath);
    public bool HasCustomOverride { get; init; }

    public string TitleLine => SlotId >= 0 ? $"#{SlotId:00}  {ThemeName}" : FileName;
    public string MetaLine =>
        $"{SizeBytes / 1048576.0:0.00} MB" +
        (HasRefTexture ? " | Ref.i3i" : string.Empty) +
        (HasCustomOverride ? " | Custom\\ Aktif" : string.Empty);
}

public static class ShowroomLibraryService
{
    public const string DefaultGameDir = @"D:\PointBlank Lotus";
    public static string DefaultBackgroundDir => Path.Combine(DefaultGameDir, @"Gui\Showroom\Background");
    public static string DefaultCustomBackgroundDir => Path.Combine(DefaultGameDir, @"Custom\Gui\Showroom\Background");

    private static readonly Regex SlotRegex = new(@"^Showroom_(\d{2})_(.+)\.i3s$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<ShowroomLibraryEntry> ScanLibrary(string backgroundDir, string? customBackgroundDir = null)
    {
        var list = new List<ShowroomLibraryEntry>();
        if (!Directory.Exists(backgroundDir)) return list;

        string customDir = customBackgroundDir ?? DefaultCustomBackgroundDir;
        foreach (string path in Directory.EnumerateFiles(backgroundDir, "*.i3s").OrderBy(Path.GetFileName))
        {
            string fname = Path.GetFileName(path);
            if (fname.EndsWith(".i3s.i3s", StringComparison.OrdinalIgnoreCase))
                continue;

            var fi = new FileInfo(path);
            int slotId = -1;
            string theme = Path.GetFileNameWithoutExtension(fname);
            var m = SlotRegex.Match(fname);
            if (m.Success)
            {
                slotId = int.Parse(m.Groups[1].Value);
                theme = m.Groups[2].Value;
            }

            string refPath = Path.Combine(backgroundDir, Path.GetFileNameWithoutExtension(fname) + "_Ref.i3i");
            bool hasCustom = Directory.Exists(customDir) && File.Exists(Path.Combine(customDir, fname));

            list.Add(new ShowroomLibraryEntry
            {
                FullPath = path,
                FileName = fname,
                SlotId = slotId,
                ThemeName = theme,
                SizeBytes = fi.Length,
                RefTexturePath = File.Exists(refPath) ? refPath : string.Empty,
                HasCustomOverride = hasCustom
            });
        }
        return list;
    }

    public static List<string> FindDuplicateDoubleExtFiles(string backgroundDir)
    {
        if (!Directory.Exists(backgroundDir)) return new List<string>();
        return Directory.EnumerateFiles(backgroundDir, "*.i3s.i3s").OrderBy(Path.GetFileName).ToList();
    }

    public static (int DeletedCount, long FreedBytes) CleanDuplicateDoubleExtFiles(string backgroundDir)
    {
        int count = 0;
        long freed = 0;
        foreach (string f in FindDuplicateDoubleExtFiles(backgroundDir))
        {
            long len = new FileInfo(f).Length;
            File.Delete(f);
            count++;
            freed += len;
        }
        return (count, freed);
    }

    public static int FindNextFreeSlotId(string backgroundDir)
    {
        var used = new HashSet<int>(ScanLibrary(backgroundDir).Where(e => e.SlotId >= 0).Select(e => e.SlotId));
        for (int id = 18; id <= 99; id++)
            if (!used.Contains(id)) return id;
        for (int id = 1; id < 18; id++)
            if (!used.Contains(id)) return id;
        return 99;
    }

    public static string DeployToCustomOverride(I3R2ShowroomDocument doc, string? customBackgroundDir = null, string? overrideFileName = null)
    {
        string targetDir = customBackgroundDir ?? DefaultCustomBackgroundDir;
        Directory.CreateDirectory(targetDir);
        string fname = string.IsNullOrWhiteSpace(overrideFileName)
            ? Path.GetFileName(doc.SourcePath)
            : overrideFileName.Trim();
        if (string.IsNullOrWhiteSpace(fname)) fname = "Showroom_16_2026PBIC.i3s";
        string dest = Path.Combine(targetDir, fname);
        doc.Save(dest, createBackup: true);
        return dest;
    }
}
