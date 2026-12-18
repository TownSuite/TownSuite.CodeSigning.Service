using System.IO.Compression;
using System.Text;
using TownSuite.CodeSigning.Client;

namespace TownSuite.CodeSigning.ClientTests;

[TestFixture]
public class NupkgContainerTests
{
    private string _tempDir = string.Empty;
    private string _unsignedDllBytes = string.Empty;
    private string _signedDllBytes = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);

        var testDir = TestContext.CurrentContext.TestDirectory;
        _unsignedDllBytes = File.ReadAllBytes(Path.Combine(testDir, "test_unsigned.dll")) is { } b
            ? Convert.ToBase64String(b)
            : throw new InvalidOperationException("test_unsigned.dll missing from test output");
        _signedDllBytes = File.ReadAllBytes(Path.Combine(testDir, "test_already_signed.dll")) is { } s
            ? Convert.ToBase64String(s)
            : throw new InvalidOperationException("test_already_signed.dll missing from test output");
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
            // ignore cleanup errors
        }
    }

    private string CreateTestPackage(string name = "test.nupkg", params (string EntryName, byte[] Content)[] entries)
    {
        string path = Path.Combine(_tempDir, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryName, content) in entries)
        {
            var entry = archive.CreateEntry(entryName);
            using var stream = entry.Open();
            stream.Write(content);
        }

        return path;
    }

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    private static (string EntryName, byte[] Content) ReadEntry(ZipArchive archive, string entryName)
    {
        var entry = archive.GetEntry(entryName) ?? throw new InvalidOperationException($"Entry '{entryName}' missing");
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return (entryName, memory.ToArray());
    }

    [Test]
    public void Extract_FindsInnerBinaries_InEntryOrder()
    {
        string package = CreateTestPackage(entries: new[]
        {
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)),
            ("notes.txt", Text("hello")),
            ("tools/b.exe", Convert.FromBase64String(_unsignedDllBytes)),
        });

        var extracted = NupkgContainer.Extract(package, detached: false);
        try
        {
            Assert.AreEqual(2, extracted.FilesToSign.Count);
            Assert.That(extracted.FilesToSign[0], Does.EndWith(Path.Combine("lib", "a.dll")));
            Assert.That(extracted.FilesToSign[1], Does.EndWith(Path.Combine("tools", "b.exe")));
            Assert.That(extracted.Entries.Select(e => e.Name),
                Is.EqualTo(new[] { "lib/a.dll", "notes.txt", "tools/b.exe" }));
            Assert.That(File.ReadAllText(extracted.Entries[1].TempPath!), Is.EqualTo("hello"));
        }
        finally
        {
            NupkgContainer.Cleanup(extracted);
        }
    }

    [Test]
    public void Extract_SkipsAlreadySignedFile_InEmbeddedMode_ButIncludesItWhenDetached()
    {
        string package = CreateTestPackage(entries: new[]
        {
            ("signed.dll", Convert.FromBase64String(_signedDllBytes)),
            ("unsigned.dll", Convert.FromBase64String(_unsignedDllBytes)),
        });

        var embedded = NupkgContainer.Extract(package, detached: false);
        try
        {
            Assert.AreEqual(1, embedded.FilesToSign.Count);
            Assert.That(embedded.FilesToSign[0], Does.EndWith("unsigned.dll"));
        }
        finally
        {
            NupkgContainer.Cleanup(embedded);
        }

        var detached = NupkgContainer.Extract(package, detached: true);
        try
        {
            Assert.AreEqual(2, detached.FilesToSign.Count);
        }
        finally
        {
            NupkgContainer.Cleanup(detached);
        }
    }

    [Test]
    public void Extract_RejectsZipSlipEntry()
    {
        string package = CreateTestPackage(entries: new[]
        {
            ("../evil.dll", Convert.FromBase64String(_unsignedDllBytes)),
        });

        Assert.Throws<InvalidDataException>(() => NupkgContainer.Extract(package, detached: false));
    }

    [Test]
    public void Repack_KeepsEntriesOrderAndUnchangedContent_ReplacesSignedFile()
    {
        string package = CreateTestPackage(entries: new[]
        {
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)),
            ("notes.txt", Text("must survive")),
            ("lib/b.exe", Convert.FromBase64String(_unsignedDllBytes)),
        });

        var extracted = NupkgContainer.Extract(package, detached: false);
        try
        {
            // Simulate the signing service: replace the inner file's bytes.
            foreach (string file in extracted.FilesToSign)
            {
                File.WriteAllBytes(file, Text("signed-bytes:" + Path.GetFileName(file)));
            }

            NupkgContainer.Repack(extracted, detached: false);
            Assert.IsTrue(extracted.Repacked);

            using var archive = ZipFile.OpenRead(package);
            Assert.That(archive.Entries.Select(e => e.FullName),
                Is.EqualTo(new[] { "lib/a.dll", "notes.txt", "lib/b.exe" }));
            Assert.That(ReadEntry(archive, "notes.txt").Content, Is.EqualTo(Text("must survive")));
            Assert.That(ReadEntry(archive, "lib/a.dll").Content, Is.EqualTo(Text("signed-bytes:a.dll")));
            Assert.That(ReadEntry(archive, "lib/b.exe").Content, Is.EqualTo(Text("signed-bytes:b.exe")));
        }
        finally
        {
            NupkgContainer.Cleanup(extracted);
        }
    }

    [Test]
    public void Repack_PreservesDirectoryEntries()
    {
        string package = CreateTestPackage(entries: new[]
        {
            ("lib/", Array.Empty<byte>()),
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)),
        });

        var extracted = NupkgContainer.Extract(package, detached: false);
        try
        {
            NupkgContainer.Repack(extracted, detached: false);

            using var archive = ZipFile.OpenRead(package);
            Assert.That(archive.Entries.Select(e => e.FullName), Is.EqualTo(new[] { "lib/", "lib/a.dll" }));
            Assert.IsTrue(archive.Entries[0].FullName.EndsWith("/"));
        }
        finally
        {
            NupkgContainer.Cleanup(extracted);
        }
    }

    [Test]
    public void Repack_DetachedMode_AddsSigSidecarInsidePackage()
    {
        string package = CreateTestPackage(entries: new[]
        {
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)),
        });

        var extracted = NupkgContainer.Extract(package, detached: true);
        try
        {
            string dll = extracted.FilesToSign[0];
            File.WriteAllBytes(dll, Text("signed-bytes"));
            File.WriteAllText(dll + ".sig", "fake-sig");

            NupkgContainer.Repack(extracted, detached: true);

            using var archive = ZipFile.OpenRead(package);
            Assert.That(archive.Entries.Select(e => e.FullName),
                Is.EqualTo(new[] { "lib/a.dll", "lib/a.dll.sig" }));
            Assert.That(ReadEntry(archive, "lib/a.dll.sig").Content, Is.EqualTo(Text("fake-sig")));
        }
        finally
        {
            NupkgContainer.Cleanup(extracted);
        }
    }

    [Test]
    public void FindNupkgs_MatchesFolderPatternsAndExplicitFiles_Deduplicates()
    {
        string folder = Path.Combine(_tempDir, "packages");
        Directory.CreateDirectory(folder);
        string found = Path.Combine(folder, "a.nupkg");
        File.WriteAllText(found, "x");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "x");
        string explicitPackage = Path.Combine(_tempDir, "c.nupkg");
        File.WriteAllText(explicitPackage, "x");

        var result = NupkgContainer.FindNupkgs(
            new List<(string, string[])> { (folder, new[] { "*.nupkg" }) },
            new List<string> { explicitPackage, found, Path.Combine(folder, "missing.nupkg") });

        Assert.That(result, Is.EquivalentTo(new[] { found, explicitPackage }));
    }

    [Test]
    public void HasPackageSignature_DetectsExistingPackageSignature()
    {
        string signedPackage = CreateTestPackage("signed.nupkg",
            ("test.nuspec", Text("<nuspec />")),
            ("test.1.0.0.signature.p7s", Text("p7s-bytes")),
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)));
        string plainPackage = CreateTestPackage("plain.nupkg",
            ("test.nuspec", Text("<nuspec />")),
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)));

        Assert.IsTrue(NupkgContainer.HasPackageSignature(signedPackage));
        Assert.IsFalse(NupkgContainer.HasPackageSignature(plainPackage));
    }

    [Test]
    public void Repack_DetachedMode_ReplacesStaleSigEntry_InsteadOfDuplicatingIt()
    {
        // A package an earlier -detached run already signed: the stale lib/a.dll.sig must be
        // replaced by the fresh sidecar, not written into the zip a second time.
        string package = CreateTestPackage(entries: new[]
        {
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)),
            ("lib/a.dll.sig", Text("stale-sig")),
            ("notes.txt", Text("must survive")),
        });

        var extracted = NupkgContainer.Extract(package, detached: true);
        try
        {
            string dll = extracted.FilesToSign[0];
            File.WriteAllBytes(dll, Text("signed-bytes"));
            File.WriteAllText(dll + ".sig", "fresh-sig");

            NupkgContainer.Repack(extracted, detached: true);

            using var archive = ZipFile.OpenRead(package);
            Assert.That(archive.Entries.Select(e => e.FullName),
                Is.EqualTo(new[] { "lib/a.dll", "notes.txt", "lib/a.dll.sig" }));
            Assert.That(ReadEntry(archive, "lib/a.dll.sig").Content, Is.EqualTo(Text("fresh-sig")));
            Assert.That(ReadEntry(archive, "notes.txt").Content, Is.EqualTo(Text("must survive")));
        }
        finally
        {
            NupkgContainer.Cleanup(extracted);
        }
    }

    [Test]
    public void Repack_DetachedMode_KeepsSigEntry_WhoseFileWasNotResigned()
    {
        // Only sidecars for files signed in this run replace existing entries; a .sig whose
        // file was not signed passes through untouched.
        string package = CreateTestPackage(entries: new[]
        {
            ("lib/a.dll", Convert.FromBase64String(_unsignedDllBytes)),
            ("tools/x.ps1.sig", Text("ps1-sig")),
        });

        var extracted = NupkgContainer.Extract(package, detached: true);
        try
        {
            string dll = extracted.FilesToSign[0];
            File.WriteAllBytes(dll, Text("signed-bytes"));
            File.WriteAllText(dll + ".sig", "fresh-sig");

            NupkgContainer.Repack(extracted, detached: true);

            using var archive = ZipFile.OpenRead(package);
            Assert.That(archive.Entries.Select(e => e.FullName),
                Is.EqualTo(new[] { "lib/a.dll", "tools/x.ps1.sig", "lib/a.dll.sig" }));
            Assert.That(ReadEntry(archive, "tools/x.ps1.sig").Content, Is.EqualTo(Text("ps1-sig")));
        }
        finally
        {
            NupkgContainer.Cleanup(extracted);
        }
    }
}