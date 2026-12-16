using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using TownSuite.CodeSigning.Service;

namespace TownSuite.CodeSigning.Tests
{
    [TestFixture]
    public class SigningQueueTest
    {
        private DirectoryInfo _root = null!;
        private DirectoryInfo _folder = null!;
        private readonly List<SigningQueue> _queues = new();

        // What a stuck signer waits for. Signing slots are shared by the whole test run, so TearDown lets go of them.
        private TaskCompletionSource<(bool, string)> _stuck = null!;

        [SetUp]
        public void SetUp()
        {
            _stuck = new TaskCompletionSource<(bool, string)>();
            _root = Directory.CreateTempSubdirectory();
            _folder = _root.CreateSubdirectory("batch");
            File.WriteAllText(InFolder("a.workingfile.dll"), "original");
        }

        [TearDown]
        public async Task TearDown()
        {
            _stuck.SetResult((false, "stuck"));
            foreach (var queue in _queues)
            {
                await queue.StopAsync(CancellationToken.None);
                queue.Dispose();
            }
            _queues.Clear();
            _root.Delete(true);
        }

        private sealed class FakeSigner(Func<string, Task<(bool, string)>> sign) : ISigner
        {
            public Task<(bool IsSigned, string Message)> SignAsync(string workingDir, string[] files) =>
                sign(Path.Combine(workingDir, files[0]));

            public string? FindResultFile(DirectoryInfo workingFolder, string id) =>
                workingFolder.GetFiles($"{id}.workingfile*").FirstOrDefault()?.FullName;
        }

        private static readonly SigningJob Job = new("batch", false, ["a.workingfile.dll"]);

        private static Task<(bool, string)> AppendSignature(string file)
        {
            File.AppendAllText(file, "+signature");
            return Task.FromResult((true, ""));
        }

        private string InFolder(string name) => Path.Combine(_folder.FullName, name);

        private SigningQueue NewQueue(Func<string, Task<(bool, string)>> sign)
        {
            var queue = new SigningQueue(OneTimeUnitTestSetup.SignToolSettings!, NSubstitute.Substitute.For<ILogger>(),
                _ => new FakeSigner(sign), _root.FullName);
            _queues.Add(queue);
            return queue;
        }

        private async Task<string> WaitForFile(string name)
        {
            for (int i = 0; i < 200 && !File.Exists(InFolder(name)); i++)
            {
                await Task.Delay(25);
            }
            return await File.ReadAllTextAsync(InFolder(name));
        }

        [Test]
        public async Task JobLeftWaiting_IsSignedAfterARestart()
        {
            NewQueue(AppendSignature).Submit(_folder, Job);

            await NewQueue(AppendSignature).StartAsync(CancellationToken.None);

            await WaitForFile("batch.signed");
            Assert.That(File.ReadAllText(InFolder("a.workingfile.dll")), Is.EqualTo("original+signature"));
        }

        [Test]
        public async Task JobInterruptedHalfway_IsSignedAgainFromTheOriginal()
        {
            var halfway = new TaskCompletionSource();
            var first = NewQueue(file =>
            {
                File.WriteAllText(file, "half written");
                halfway.SetResult();
                return _stuck.Task;
            });
            await first.StartAsync(CancellationToken.None);
            first.Submit(_folder, Job);
            await halfway.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await NewQueue(AppendSignature).StartAsync(CancellationToken.None);

            await WaitForFile("batch.signed");
            Assert.That(File.ReadAllText(InFolder("a.workingfile.dll")), Is.EqualTo("original+signature"));
        }

        [Test]
        public async Task JobThatKeepsStoppingTheService_IsGivenUp()
        {
            NewQueue(AppendSignature).Submit(_folder, Job with { Attempts = 3 });

            await NewQueue(AppendSignature).StartAsync(CancellationToken.None);

            Assert.That(await WaitForFile("batch.error"), Does.Contain("3 times"));
        }

        [Test]
        public async Task FinishedJob_IsNotSignedAgain()
        {
            NewQueue(AppendSignature).Submit(_folder, Job);
            File.WriteAllText(InFolder("batch.signed"), "true");

            var queue = NewQueue(AppendSignature);
            await queue.StartAsync(CancellationToken.None);

            Assert.That(queue.LastActivityUtc, Is.Null);
        }

        [Test]
        public async Task UnreadableJob_IsReportedAsFailed()
        {
            File.WriteAllText(InFolder("batch.job"), "{ not json");

            await NewQueue(AppendSignature).StartAsync(CancellationToken.None);

            Assert.That(await WaitForFile("batch.error"), Does.Contain("restarted"));
        }

        [Test]
        public async Task SignerThatThrows_ReportsTheErrorAndTheNextJobStillRuns()
        {
            var queue = NewQueue(file => file.Contains("bad") ? throw new InvalidOperationException("boom") : AppendSignature(file));
            await queue.StartAsync(CancellationToken.None);
            File.WriteAllText(InFolder("bad.workingfile"), "x");

            queue.Submit(_folder, new SigningJob("bad", false, ["bad.workingfile"]));
            Assert.That(await WaitForFile("bad.error"), Is.EqualTo("boom"));
            queue.Submit(_folder, Job);
            await WaitForFile("batch.signed");

            Assert.That(queue.FailedCount, Is.EqualTo(1));
        }

        [Test]
        public void SameJobSubmittedTwice_IsQueuedOnce()
        {
            var queue = NewQueue(AppendSignature);

            Assert.That(queue.Submit(_folder, Job), Is.True);
            Assert.That(queue.Submit(_folder, Job), Is.False);
            Assert.That(queue.QueueDepth, Is.EqualTo(1));
        }

        [Test]
        public async Task JobsWaitingBehindLongOnes_AreNotAStall()
        {
            var settings = OneTimeUnitTestSetup.SignToolSettings!;
            var queue = NewQueue(_ => _stuck.Task);
            await queue.StartAsync(CancellationToken.None);
            int workers = Queuing.MaxConcurrency(settings);
            for (int i = 0; i <= workers; i++)
            {
                var folder = _root.CreateSubdirectory($"job{i}");
                File.Copy(InFolder("a.workingfile.dll"), Path.Combine(folder.FullName, "a.workingfile.dll"));
                queue.Submit(folder, Job);
            }
            for (int i = 0; i < 200 && queue.InFlight == 0; i++)
            {
                await Task.Delay(25);
            }
            var check = new SigningHealthCheck(new Settings { SignToolOptions = "", HealthCheckQueueStallInMs = 50 },
                NSubstitute.Substitute.For<ILogger>(), queue);

            await Task.Delay(200);
            var result = await check.CheckHealthAsync(new HealthCheckContext());

            Assert.That(queue.QueueDepth, Is.GreaterThan(0));
            Assert.That(result.Status, Is.Not.EqualTo(HealthStatus.Unhealthy));
        }

        [Test]
        public void UnfinishedJob_IsNeverCleanedUp()
        {
            DateTime later = DateTime.Now.AddHours(2);
            Assert.That(CleanerService.IsExpired(_folder, DateTime.Now), Is.False);
            Assert.That(CleanerService.IsExpired(_folder, later), Is.True);

            NewQueue(AppendSignature).Submit(_folder, Job);
            Assert.That(CleanerService.IsExpired(_folder, later), Is.False);

            File.WriteAllText(InFolder("batch.signed"), "true");
            Assert.That(CleanerService.IsExpired(_folder, later), Is.True);
        }

        [Test]
        public async Task UploadSentAgain_IsOneFileInOneJob()
        {
            var queue = NewQueue(AppendSignature);
            string batchId = Guid.NewGuid().ToString(), fileId = Guid.NewGuid().ToString();
            var headers = new Dictionary<string, StringValues> { ["X-BatchId"] = batchId, ["X-FileId"] = fileId };
            async Task<Microsoft.AspNetCore.Http.IResult> Upload() => await BatchedSigning.Sign(headers,
                new MemoryStream([1, 2, 3]), NSubstitute.Substitute.For<ILogger>(), queue);

            await Upload();
            headers["X-BatchReady"] = "true";
            var submitted = await Upload();
            var sentAgain = await Upload();
            headers["X-FileId"] = Guid.NewGuid().ToString();
            var tooLate = await Upload();

            var folder = new DirectoryInfo(Path.Combine(BatchedSigning.GetTempFolder(), batchId));
            Assert.Multiple(() =>
            {
                Assert.That((submitted as Ok<string>)?.Value, Is.EqualTo(fileId));
                Assert.That((sentAgain as Ok<string>)?.Value, Is.EqualTo(fileId));
                Assert.That((tooLate as ProblemHttpResult)?.StatusCode, Is.EqualTo(409));
                Assert.That(folder.GetFiles("*.workingfile*"), Has.Length.EqualTo(1));
                Assert.That(queue.QueueDepth, Is.EqualTo(1));
            });
        }

        [Test]
        public async Task ResultIsKept_UntilAllOfItWasRead()
        {
            string file = InFolder("a.workingfile.dll");
            await using (var broken = new TempFileStream(file, null))
            {
                broken.ReadByte();
            }
            Assert.That(File.Exists(file), Is.True);

            await using (var complete = new TempFileStream(file, _folder))
            {
                await complete.CopyToAsync(Stream.Null);
            }
            Assert.That(_folder.Exists && Directory.Exists(_folder.FullName), Is.False);
        }
    }
}
