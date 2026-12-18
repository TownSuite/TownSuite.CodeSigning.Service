using System.IO.Compression;

namespace TownSuite.CodeSigning.Client;

/// <summary>
/// Signs the binaries inside a NuGet package (.nupkg). A .nupkg is a zip, so the package is
/// extracted to a temp folder, its .dll/.exe files go through the normal signing flow, and the
/// package is then repacked with the signed files in place - the same inside-out order
/// dotnet/sign uses (sign the inner files first, then repack the container).
///
/// The package itself is not Authenticode-signed here; NuGet package signing (a repository
/// counter-signature over the .nupkg) is a separate concern and out of scope.
/// </summary>
internal static class NupkgContainer
{
    /// <summary>
    /// One .nupkg taken apart: where it came from, where its entries were extracted to, and the
    /// ordered manifest needed to put it back together.
    /// </summary>
    internal sealed class ExtractedPackage
    {
        public required string NupkgPath { get; init; }
        public required string ExtractDir { get; init; }

        /// <summary>Entry manifest in the order the entries appear in the package.</summary>
        public List<EntryInfo> Entries { get; } = new();

        /// <summary>
        /// Temp paths of the inner .dll/.exe files that should go through the signing flow.
        /// </summary>
        public List<string> FilesToSign { get; } = new();

        public bool Repacked { get; set; }
    }

    internal sealed class EntryInfo
    {
        /// <summary>Entry name exactly as stored in the zip (forward slashes, directories end with '/').</summary>
        public required string Name { get; init; }
        public required bool IsDirectory { get; init; }
        public DateTimeOffset LastWriteTime { get; init; }
        public int ExternalAttributes { get; init; }

        /// <summary>Path the entry was extracted to; set for file entries only.</summary>
        public string? TempPath { get; set; }
    }

    /// <summary>
    /// Finds the .nupkg files to process from folder/pattern pairs and explicit file paths.
    /// Duplicate paths (same file given twice) are returned once.
    /// </summary>
    public static List<string> FindNupkgs(List<(string Folder, string[] Files)> folderFilePairs,
        List<string> explicitFiles)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        void Add(string path)
        {
            if (!path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"Skipping non-package file: {path}");
                return;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Skipping invalid path '{path}': {ex.Message}");
                return;
            }

            if (!File.Exists(fullPath))
            {
                Console.WriteLine($"Skipping missing file: {fullPath}");
                return;
            }

            if (seen.Add(fullPath))
            {
                found.Add(fullPath);
            }
        }

        foreach (var (folder, patterns) in folderFilePairs)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                continue;
            }

            foreach (var pattern in patterns)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    continue;
                }

                try
                {
                    foreach (var file in Directory.GetFiles(folder.Trim(), pattern.Trim()))
                    {
                        Add(file);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Could not scan '{folder}' for '{pattern}': {ex.Message}");
                }
            }
        }

        foreach (var file in explicitFiles)
        {
            Add(file);
        }

        return found;
    }

    /// <summary>
    /// True if the package already carries a NuGet package signature (a .signature.p7s part,
    /// e.g. counter-signed by nuget.org or signed by the author). Signing the binaries inside
    /// would invalidate that signature and restore would fail its integrity check (NU3008),
    /// so such packages must be left untouched.
    /// </summary>
    public static bool HasPackageSignature(string nupkgPath)
    {
        using var archive = ZipFile.OpenRead(nupkgPath);
        return archive.Entries.Any(e =>
            e.FullName.EndsWith(".signature.p7s", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Extracts a .nupkg to a fresh temp folder and records the ordered entry manifest.
    /// Rejects entries whose path would escape the temp folder (zip-slip).
    /// </summary>
    public static ExtractedPackage Extract(string nupkgPath, bool detached)
    {
        var extractDir = Path.Combine(Path.GetTempPath(),
            "tscodesign-" + Path.GetFileNameWithoutExtension(nupkgPath) + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractDir);

        var package = new ExtractedPackage { NupkgPath = nupkgPath, ExtractDir = extractDir };
        string root = Path.GetFullPath(extractDir);

        try
        {
            using var archive = ZipFile.OpenRead(nupkgPath);
            foreach (var entry in archive.Entries)
            {
                var info = new EntryInfo
                {
                    Name = entry.FullName,
                    IsDirectory = entry.FullName.EndsWith("/", StringComparison.Ordinal),
                    LastWriteTime = entry.LastWriteTime,
                    ExternalAttributes = entry.ExternalAttributes
                };
                package.Entries.Add(info);

                if (info.IsDirectory)
                {
                    continue;
                }

                string target = ResolveSafely(root, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
                info.TempPath = target;

                string ext = Path.GetExtension(target).ToLowerInvariant();
                if (ext is ".dll" or ".exe" && (detached || !FileHelpers.HasEmbeddedDigitalSignature(target)))
                {
                    package.FilesToSign.Add(target);
                }
            }
        }
        catch
        {
            // The caller never gets the package object, so clean up here instead of leaking the folder.
            Cleanup(package);
            throw;
        }

        return package;
    }

    /// <summary>
    /// Rebuilds the .nupkg from the (possibly signed) extracted files, keeping every entry's
    /// name, order, timestamp and unix attributes. Entries are deflated; per-entry compression
    /// levels are not readable back from a zip via ZipArchive, so the original level cannot be
    /// preserved exactly. In detached mode a .sig sidecar produced next to a signed inner file
    /// is added to the package as well; a .sig entry the fresh sidecar replaces (a package an
    /// earlier run already signed) is not carried through, so the name is never written twice.
    /// The original package is replaced only once the new one is fully written.
    /// </summary>
    public static void Repack(ExtractedPackage package, bool detached)
    {
        // In detached mode a fresh .sig sidecar is appended for every signed file. When the
        // package already carried that .sig (an earlier run signed it), the stale entry must
        // not also be written from the manifest, or the zip would hold the name twice.
        var supersededSigNames = new HashSet<string>(StringComparer.Ordinal);
        if (detached)
        {
            foreach (var info in package.Entries)
            {
                if (info.TempPath is not null && File.Exists(info.TempPath + ".sig"))
                {
                    supersededSigNames.Add(info.Name + ".sig");
                }
            }
        }

        string tempOutput = package.NupkgPath + ".signing-tmp";
        try
        {
            using (var archive = ZipFile.Open(tempOutput, ZipArchiveMode.Create))
            {
                foreach (var info in package.Entries)
                {
                    if (info.TempPath is null)
                    {
                        // Directory entries carry no file content; recreate the entry as-is.
                        var directoryEntry = archive.CreateEntry(info.Name, CompressionLevel.Optimal);
                        directoryEntry.LastWriteTime = info.LastWriteTime;
                        directoryEntry.ExternalAttributes = info.ExternalAttributes;
                        continue;
                    }

                    if (supersededSigNames.Contains(info.Name))
                    {
                        // Stale sidecar from an earlier run; the fresh one is appended below.
                        continue;
                    }

                    WriteEntry(archive, info.Name, info.LastWriteTime, info.ExternalAttributes,
                        File.OpenRead(info.TempPath));
                }

                if (detached)
                {
                    foreach (var info in package.Entries)
                    {
                        if (info.TempPath is null)
                        {
                            continue;
                        }

                        string sigPath = info.TempPath + ".sig";
                        if (File.Exists(sigPath))
                        {
                            WriteEntry(archive, info.Name + ".sig", DateTimeOffset.Now, 0,
                                File.OpenRead(sigPath));
                        }
                    }
                }
            }

            File.Move(tempOutput, package.NupkgPath, overwrite: true);
            package.Repacked = true;
            Console.WriteLine($"Repacked package with signed files: {package.NupkgPath}");
        }
        catch
        {
            TryDelete(tempOutput);
            throw;
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, DateTimeOffset lastWriteTime,
        int externalAttributes, Stream content)
    {
        using (content)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = lastWriteTime;
            entry.ExternalAttributes = externalAttributes;
            using var target = entry.Open();
            content.CopyTo(target);
        }
    }

    /// <summary>Removes the temp folder. Safe to call more than once.</summary>
    public static void Cleanup(ExtractedPackage package)
    {
        TryDelete(package.ExtractDir);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not clean up '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Resolves an entry name inside the extract root and throws if it escapes it (zip-slip),
    /// so a crafted package cannot write outside its own temp folder.
    /// </summary>
    private static string ResolveSafely(string root, string entryName)
    {
        string relative = entryName.Replace('\\', '/');
        foreach (var segment in relative.Split("/", StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
            {
                throw new InvalidDataException(
                    $"Package entry '{entryName}' is not allowed to point outside the package folder.");
            }
        }

        string target = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Package entry '{entryName}' points outside the package folder.");
        }

        return target;
    }
}