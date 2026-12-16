using System.Diagnostics;
using Microsoft.Extensions.Logging;
using TownSuite.CodeSigning.Service;

namespace TownSuite.CodeSigning.Tests
{
    /// <summary>
    /// Large batches take several signtool commands. A script that logs its arguments, one line per
    /// command, stands in for signtool.
    /// </summary>
    [TestFixture]
    public class SignerSplitTest
    {
        private static readonly bool Windows = OperatingSystem.IsWindows();
        private string _folder;

        [SetUp]
        public void SetUp() => _folder = Directory.CreateTempSubdirectory().FullName;

        [TearDown]
        public void TearDown() => Directory.Delete(_folder, true);

        /// <param name="secondCommand">Script lines that only the second command runs.</param>
        private Signer CreateSigner(string secondCommand = "", int timeoutInMs = 60000)
        {
            string tool = Path.Combine(_folder, Windows ? "tool.cmd" : "tool.sh");
            File.WriteAllText(tool, Windows
                ? $"@echo off\r\necho %*>>commands.log\r\nif not exist first goto first\r\n{secondCommand}\r\nexit /b 0\r\n:first\r\necho 1>first\r\nexit /b 0\r\n"
                : $"#!/bin/sh\necho \"$*\" >>commands.log\nif [ ! -f first ]; then touch first; exit 0; fi\n{secondCommand}\nexit 0\n");
            if (!Windows)
            {
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var settings = new Settings
            {
                SignToolPath = tool,
                SignToolOptions = "sign /v \"{FilePath}\"",
                SigntoolTimeoutInMs = timeoutInMs
            };
            return new Signer(settings, NSubstitute.Substitute.For<ILogger>());
        }

        private static string[] Files(int count) =>
            Enumerable.Range(0, count).Select(_ => $"{Guid.NewGuid()}.workingfile.dll").ToArray();

        private string[] Commands() => File.ReadAllLines(Path.Combine(_folder, "commands.log"));

        [Test]
        public async Task LargeBatch_EveryFileIsSignedOnce_InCommandsThatFit()
        {
            string[] files = Files(1000);

            var result = await CreateSigner().SignAsync(_folder, files);

            Assert.That(result.IsSigned, Is.True, result.Message);
            string[] commands = Commands();
            Assert.That(commands, Has.Length.GreaterThan(1));
            Assert.That(commands.Max(c => c.Length), Is.LessThanOrEqualTo(8000));
            Assert.That(commands, Has.All.StartsWith("sign /v "));
            Assert.That(commands.SelectMany(c => c.Trim().Split(' ').Skip(2)), Is.EqualTo(files));
        }

        [TestCase(1)]
        [TestCase(100)]
        public async Task SmallBatch_IsOneCommand(int count)
        {
            var result = await CreateSigner().SignAsync(_folder, Files(count));

            Assert.That(result.IsSigned, Is.True, result.Message);
            Assert.That(Commands(), Has.Length.EqualTo(1));
        }

        [Test]
        public async Task CommandFails_TheBatchFailsWithItsOutput_AndNoMoreCommandsRun()
        {
            string fail = Windows ? "echo no private key\r\nexit /b 1" : "echo no private key\nexit 1";

            var result = await CreateSigner(fail).SignAsync(_folder, Files(1000));

            Assert.That(result.IsSigned, Is.False);
            Assert.That(result.Message, Does.Contain("no private key"));
            Assert.That(Commands(), Has.Length.EqualTo(2));
        }

        [Test]
        public async Task CommandHangs_ItsOwnTimeoutStopsIt()
        {
            string hang = Windows ? "ping -n 120 127.0.0.1 >nul" : "sleep 120";
            var elapsed = Stopwatch.StartNew();

            var result = await CreateSigner(hang, timeoutInMs: 20).SignAsync(_folder, Files(1000));

            Assert.That(result.IsSigned, Is.False);
            Assert.That(result.Message, Does.Contain("signtool timeout reached"));
            Assert.That(Commands(), Has.Length.EqualTo(2));
            // One timeout for the whole batch would be 20 seconds.
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)));
        }

        [Test]
        public async Task NoFiles_Fails()
        {
            var result = await CreateSigner().SignAsync(_folder, []);

            Assert.That(result.IsSigned, Is.False);
        }
    }
}
