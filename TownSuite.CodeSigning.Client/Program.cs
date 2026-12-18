using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using TownSuite.CodeSigning.Client;

string[] filepaths = null;
string folder = string.Empty;
var folderFilePairs = new List<(string Folder, string[] Files)>();
var recursiveFolderFilePairs = new List<(string Folder, string[] Files)>();
var nupkgFolderFilePairs = new List<(string Folder, string[] Files)>();
var nupkgFilePaths = new List<string>();
string url = string.Empty;
string baseurl = string.Empty;
string token = string.Empty;
bool quickFail = false;
bool ignoreFailures = false;
bool ignoreCerts = false;
bool detached = false;
bool status = false;
int timeoutInMs = 10000;
int batchTimeoutInSeconds = 1200;
string[] excludeFolders = Array.Empty<string>();

for (int i = 0; i < args.Length; i++)
{
    if (string.Equals(args[i], "-file", StringComparison.InvariantCultureIgnoreCase))
    {
        filepaths = args[i + 1].Split(";", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
    else if (string.Equals(args[i], "-folders", StringComparison.InvariantCultureIgnoreCase))
    {
        string value = args[i + 1];
        int pipeIndex = value.IndexOf('|');
        if (pipeIndex < 0)
        {
            Console.WriteLine("-folders entries must use | to separate folder from files. Example: -folders \"C:\\path|*.dll;*.exe\"");
            PrintHelp();
            System.Environment.Exit(-1);
        }

        string folderPath = value[..pipeIndex].Trim();
        string[] filePatterns = value[(pipeIndex + 1)..].Split(";", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        folderFilePairs.Add((folderPath, filePatterns));
    }
    else if (string.Equals(args[i], "-rfolder", StringComparison.InvariantCultureIgnoreCase))
    {
        string value = args[i + 1];
        int pipeIndex = value.IndexOf('|');
        if (pipeIndex < 0)
        {
            Console.WriteLine("-rfolder entries must use | to separate folder from files. Example: -rfolder \"C:\\path|*.dll;*.exe\"");
            PrintHelp();
            System.Environment.Exit(-1);
        }

        string folderPath = value[..pipeIndex].Trim();
        string[] filePatterns = value[(pipeIndex + 1)..].Split(";", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        recursiveFolderFilePairs.Add((folderPath, filePatterns));
    }
    else if (string.Equals(args[i], "-nupkg", StringComparison.InvariantCultureIgnoreCase))
    {
        string value = args[i + 1];
        int pipeIndex = value.IndexOf('|');
        if (pipeIndex >= 0)
        {
            string folderPath = value[..pipeIndex].Trim();
            string[] filePatterns = value[(pipeIndex + 1)..].Split(";", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            nupkgFolderFilePairs.Add((folderPath, filePatterns));
        }
        else
        {
            nupkgFilePaths.AddRange(value.Split(";", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        }
    }
    else if (string.Equals(args[i], "-folder", StringComparison.InvariantCultureIgnoreCase))
    {
        folder = args[i + 1];
    }
    else if (string.Equals(args[i], "-url", StringComparison.InvariantCultureIgnoreCase))
    {
        url = args[i + 1];
    }
    else if (string.Equals(args[i], "-baseurl", StringComparison.InvariantCultureIgnoreCase))
    {
        baseurl = args[i + 1];
    }
    else if (string.Equals(args[i], "-token", StringComparison.InvariantCultureIgnoreCase))
    {
        token = args[i + 1];
    }
    else if (string.Equals(args[i], "-tokenfile", StringComparison.InvariantCultureIgnoreCase))
    {
        string tokenFile = args[i + 1];
        token = await System.IO.File.ReadAllTextAsync(tokenFile);
    }
    else if (string.Equals(args[i], "-quickfail", StringComparison.InvariantCultureIgnoreCase))
    {
        quickFail = true;
    }
    else if (string.Equals(args[i], "-ignorefailures", StringComparison.InvariantCultureIgnoreCase))
    {
        ignoreFailures = true;
    }
    else if (string.Equals(args[i], "-detached", StringComparison.InvariantCultureIgnoreCase))
    {
        detached = true;
    }
    else if (string.Equals(args[i], "-status", StringComparison.InvariantCultureIgnoreCase))
    {
        status = true;
    }
    else if (string.Equals(args[i], "-ignorecerts", StringComparison.InvariantCultureIgnoreCase))
    {
        // Accept any HTTPS server certificate (insecure)
        ignoreCerts = true;
    }
    else if (string.Equals(args[i], "-timeout", StringComparison.InvariantCultureIgnoreCase))
    {
        if (!int.TryParse(args[i + 1], out timeoutInMs))
        {
            Console.WriteLine($"-timeout value failed to parse.  defaulting to {timeoutInMs}");
        }
    }
    else if (string.Equals(args[i], "-batchtimeout", StringComparison.InvariantCultureIgnoreCase))
    {
        if (!int.TryParse(args[i + 1], out batchTimeoutInSeconds))
        {
            Console.WriteLine($"-batchtimeout value failed to parse.  defaulting to {batchTimeoutInSeconds}");
        }
    }
    else if (string.Equals(args[i], "-excludefolders", StringComparison.InvariantCultureIgnoreCase))
    {
        excludeFolders = args[i + 1].Split(";", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
    else if (string.Equals(args[i], "-help", StringComparison.InvariantCultureIgnoreCase)
             || string.Equals(args[i], "--help", StringComparison.InvariantCultureIgnoreCase)
             || string.Equals(args[i], "-h", StringComparison.InvariantCultureIgnoreCase)
             || string.Equals(args[i], "--h", StringComparison.InvariantCultureIgnoreCase)
             || string.Equals(args[i], "/?", StringComparison.InvariantCultureIgnoreCase)
            )
    {
        PrintHelp();
    }
}

if (string.IsNullOrWhiteSpace(baseurl))
{
    baseurl = url;
}


if ((filepaths == null || filepaths.Length == 0) && folderFilePairs.Count == 0 && recursiveFolderFilePairs.Count == 0
    && nupkgFolderFilePairs.Count == 0 && nupkgFilePaths.Count == 0)
{
    Console.WriteLine("-file must be set (or use -folders / -rfolder / -nupkg)");
    PrintHelp();
    System.Environment.Exit(-1);
}

if (status)
{
    if (detached)
    {
        Console.Error.WriteLine("-status reads embedded signatures and cannot be used with -detached");
        Environment.Exit(-1);
    }

    var filesToCheck = ListFiles(includeSigned: true);
    if (filesToCheck.Count == 0)
    {
        Console.Error.WriteLine("No files found to check.");
        Environment.Exit(-3);
    }
    SignatureReport.Write(filesToCheck, Console.Out);
    return;
}

if (string.IsNullOrWhiteSpace(url))
{
    Console.WriteLine("-url must be set");
    PrintHelp();
    System.Environment.Exit(-1);
}

if (string.IsNullOrWhiteSpace(token))
{
    Console.WriteLine("-token must be set");
    PrintHelp();
    System.Environment.Exit(-1);
}


HttpClient client;
if (ignoreCerts)
{
    var handler = new HttpClientHandler();
    // Accept any server certificate (insecure - use only for testing)
    handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
    client = new HttpClient(handler)
    {
        Timeout = TimeSpan.FromMilliseconds(timeoutInMs)
    };
}
else
{
    client = new HttpClient
    {
        Timeout = TimeSpan.FromMilliseconds(timeoutInMs)
    };
}

//client.BaseAddress = new Uri(url);
if (!string.IsNullOrWhiteSpace(token))
{
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
}


try
{
    bool failures = false;
    failures = await ProcessFiles(url, quickFail, ignoreFailures, detached);

    if (failures && !ignoreFailures)
    {
        Environment.Exit(-3);
    }
}
catch (Exception ex)
{
    Console.WriteLine(ex);
    if (!ignoreFailures)
    {
        Environment.Exit(-2);
    }
}
finally
{
    client?.Dispose();
}


void PrintHelp()
{
    Console.WriteLine();
    Console.WriteLine("Options");
    Console.WriteLine("-help --help -h --h /?");
    Console.WriteLine("-file \"path to dll or exe\"");
    Console.WriteLine("    the file path can contain multiple files by ; separating them.");
    Console.WriteLine("-folder \"the folder that the dll or exe are located\"");
    Console.WriteLine("    If this is set -file is assumed to just be a filename instead of a full path.");
    Console.WriteLine("-folders \"folder|file1;file2;file3\"");
    Console.WriteLine("    A folder path and its file patterns separated by |. Files within are ; separated.");
    Console.WriteLine("    Can be specified multiple times, each folder gets its own file list.");
    Console.WriteLine("    Duplicate files across folders are detected by SHA-256 hash and only signed once.");
    Console.WriteLine("    After signing, the signed copy is distributed to all duplicate locations.");
    Console.WriteLine("-rfolder \"parentFolder|file1;file2;file3\"");
    Console.WriteLine("    A parent folder path and file patterns separated by |. Files within are ; separated.");
    Console.WriteLine("    Recursively scans all subdirectories for matching files.");
    Console.WriteLine("    Can be specified multiple times. Duplicates are detected and signed once.");
    Console.WriteLine("-nupkg \"folder|*.nupkg\" or -nupkg \"path\\to\\package.nupkg\"");
    Console.WriteLine("    Sign the .dll and .exe files inside NuGet packages. A .nupkg is a zip: the package is");
    Console.WriteLine("    extracted, its binaries go through the same batch signing flow, and the package is");
    Console.WriteLine("    repacked with the signed files (inside-out, like dotnet/sign).");
    Console.WriteLine("    Can be specified multiple times; entries without a | are explicit package paths (; separated).");
    Console.WriteLine("    With -detached a .sig sidecar is added inside the package next to each signed file.");
    Console.WriteLine("    The .nupkg itself is not Authenticode-signed (NuGet package signing is separate).");
    Console.WriteLine("-excludefolders \"name1;name2;name3\"");
    Console.WriteLine("    Semicolon separated folder names to exclude from recursive searches (e.g. obj;bin;node_modules).");
    Console.WriteLine("-url \"url to signing server\"");
    Console.WriteLine("-token \"the auth token\" or -tokenfile \"path to plain text file holding token\"");
    Console.WriteLine("-quickfail if this is set the program will exit on the first faliure.");
    Console.WriteLine("-ignorefailures if this is set the program will ignore all errors and override quickfail.");
    Console.WriteLine("-detached");
    Console.WriteLine("    If set, use detached signatures.");
    Console.WriteLine("-status");
    Console.WriteLine("    Sign nothing. Print one line of JSON per matched file: its path, its status (Signed, NotSigned,");
    Console.WriteLine("    HashMismatch or Unsupported) and who its version information says it belongs to.");
    Console.WriteLine("    Works offline on any OS, without -url or -token.");
    Console.WriteLine("    Does not look inside .nupkg packages.");
    Console.WriteLine("-ignorecerts");
    Console.WriteLine("    If set, accept any HTTPS server certificate (insecure - for testing only)");
    Console.WriteLine("-timeout \"10000\"");
    Console.WriteLine("    Timeout is in ms.  Defaults to 10000.   This is per http request.");
    Console.WriteLine("");
    Console.WriteLine("-batchtimeout");
    Console.WriteLine("    The total time permitted for the whole batch");
    Console.WriteLine("    If not set the default is 1200 seconds.");
    Console.WriteLine("");
    Console.WriteLine("Example");
    Console.WriteLine(
        ".\\TownSuite.CodeSigning.Client.exe -file \"C:\\some\\file.dll\" -url \"https://localhost:5000/sign\" -token \"the token\"");
    Console.WriteLine(
        ".\\TownSuite.CodeSigning.Client.exe -folders \"C:\\publish\\win-x64|*.dll;*.exe\" -folders \"C:\\publish\\linux-x64|*.dll;*.so\" -url \"https://localhost:5000/sign\" -token \"the token\"");
    Console.WriteLine(
        ".\\TownSuite.CodeSigning.Client.exe -rfolder \"C:\\publish|*.dll;*.exe\" -url \"https://localhost:5000/sign\" -token \"the token\"");
}


List<string> ListFiles(bool includeSigned)
{
    var files = new List<string>();

    if (folderFilePairs.Count > 0)
    {
        files.AddRange(FileHelpers.CreateFileListFromFolderFilePairs(folderFilePairs, detached, includeSigned));
    }

    if (recursiveFolderFilePairs.Count > 0)
    {
        files.AddRange(FileHelpers.CreateFileListRecursive(recursiveFolderFilePairs, detached, excludeFolders, includeSigned));
    }

    // Also include any standalone -file/-folder files
    if (filepaths != null && filepaths.Length > 0)
    {
        files.AddRange(FileHelpers.CreateFileList(filepaths, folder, detached, includeSigned));
    }

    return files;
}


async Task<bool> ProcessFiles(string url, bool quickFail, bool ignoreFailures, bool detached)
{
    // Open any .nupkg containers first so their inner binaries join the normal signing batch.
    var nupkgs = NupkgContainer.FindNupkgs(nupkgFolderFilePairs, nupkgFilePaths);
    var packages = new List<NupkgContainer.ExtractedPackage>();
    bool packageFailures = false;
    foreach (var nupkg in nupkgs)
    {
        try
        {
            if (NupkgContainer.HasPackageSignature(nupkg))
            {
                Console.WriteLine($"Skipping package {nupkg}: it already contains a package signature " +
                                  "(.signature.p7s). Signing the binaries inside would invalidate that " +
                                  "signature and restore would fail its integrity check (NU3008). " +
                                  "The package is left untouched.");
                packageFailures = true;
                continue;
            }

            var package = NupkgContainer.Extract(nupkg, detached);
            packages.Add(package);
            Console.WriteLine($"Package {nupkg}: {package.FilesToSign.Count} file(s) to sign " +
                              $"out of {package.Entries.Count(e => !e.IsDirectory)} entries.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to open package: {nupkg}");
            Console.WriteLine(ex.Message);
            packageFailures = true;
        }
    }

    try
    {
        bool failures = await ProcessFilesInner(url, quickFail, ignoreFailures, detached, packages);
        return failures || packageFailures;
    }
    finally
    {
        foreach (var package in packages)
        {
            NupkgContainer.Cleanup(package);
        }
    }
}

async Task<bool> ProcessFilesInner(string url, bool quickFail, bool ignoreFailures, bool detached,
    List<NupkgContainer.ExtractedPackage> packages)
{
    var files = ListFiles(includeSigned: false);
    foreach (var package in packages)
    {
        files.AddRange(package.FilesToSign);
    }

    if (files.Count == 0)
    {
        // An empty file list means the patterns matched nothing (or everything was
        // already signed) - treat it as a failure so a misconfigured pipeline cannot
        // silently pass as if signing succeeded. Use -ignorefailures to opt out.
        Console.WriteLine("No files found to sign. Failing verification.");
        return true;
    }

    // Deduplicate files by content hash so each unique file is only signed once
    var (uniqueFiles, duplicateMap) = FileHelpers.DeduplicateFiles(files);

    int totalFiles = files.Count;
    int uniqueCount = uniqueFiles.Count;
    int duplicateCount = totalFiles - uniqueCount;
    if (duplicateCount > 0)
    {
        Console.WriteLine($"Found {totalFiles} files to sign, {duplicateCount} duplicates detected.");
        Console.WriteLine($"Signing {uniqueCount} unique files.");
    }

    var signer = new SigningClient(client, url);

    bool signingServiceIsOnline = await signer.WaitForService();
    if (!signingServiceIsOnline)
    {
        Console.WriteLine("Signing service is not available.");
        Environment.Exit(-2);
    }

    var uploadFailures = await signer.UploadFiles(quickFail, ignoreFailures, uniqueFiles.ToArray(), detached);
    if (uploadFailures.Length > 0)
    {
        foreach (var result in uploadFailures)
        {
            Console.WriteLine($"Failed to sign file: {result.FailedFile}");
            Console.WriteLine(result.Message);
        }
        return true;
    }

    var downloadResults = await signer.DownloadSignedFiles(quickFail, ignoreFailures, batchTimeoutInSeconds);
    if (downloadResults.Length > 0)
    {
        foreach (var result in downloadResults)
        {
            Console.WriteLine($"Failed to download file: {result.FailedFile}");
            Console.WriteLine(result.Message);
        }
        return true;
    }

    // Copy signed files to all duplicate locations
    if (duplicateMap.Count > 0)
    {
        var copyFailures = FileHelpers.CopySignedFilesToDuplicates(duplicateMap, detached);
        if (copyFailures.Count > 0)
        {
            foreach (var result in copyFailures)
            {
                Console.WriteLine($"Failed to sign duplicate file: {result.FailedFile}");
                Console.WriteLine(result.Message);
            }
            return true;
        }
    }

    // Everything signed: rebuild each package around its signed files. A failure anywhere above
    // returned early, so an unsigned file can never end up repacked into a package.
    foreach (var package in packages)
    {
        if (package.FilesToSign.Count == 0)
        {
            Console.WriteLine($"Package {package.NupkgPath}: nothing to sign inside (no unsigned .dll/.exe found).");
            continue;
        }

        NupkgContainer.Repack(package, detached);
    }

    return false;
}
