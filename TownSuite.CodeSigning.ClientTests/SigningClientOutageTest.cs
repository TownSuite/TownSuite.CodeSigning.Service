using System.Net;
using TownSuite.CodeSigning.Client;

namespace TownSuite.CodeSigning.ClientTests
{
    /// <summary>The service goes away and comes back, as it does when it restarts.</summary>
    [TestFixture]
    public class SigningClientOutageTest
    {
        private string _file;

        [SetUp]
        public void SetUp()
        {
            _file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "app.dll");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test_unsigned.dll"), _file);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(Path.GetDirectoryName(_file)!, true);

        private sealed class RestartingService(params string[] failures) : HttpMessageHandler
        {
            private readonly Queue<string> _failures = new(failures);
            public readonly List<string> FileIds = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                bool isHealthCheck = request.RequestUri!.AbsolutePath == "/healthz";
                string kind = isHealthCheck ? "health" : request.Method == HttpMethod.Post ? "upload" : "poll";
                if (kind == "upload")
                {
                    FileIds.Add(request.Headers.GetValues("X-FileId").Single());
                }
                if (_failures.TryPeek(out string? failure) && failure.StartsWith(kind))
                {
                    _failures.Dequeue();
                    return failure.EndsWith("503")
                        ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                        : throw new HttpRequestException("Connection refused");
                }

                HttpContent content = kind switch
                {
                    "health" => new StringContent("Healthy"),
                    "upload" => new StringContent($"\"{FileIds.Last()}\""),
                    _ => new ByteArrayContent(File.ReadAllBytes(
                        Path.Combine(TestContext.CurrentContext.TestDirectory, "test_already_signed.dll")))
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }

        private async Task<(string FailedFile, string Message)[]> Sign(RestartingService service, int outageLimitMs = 10000)
        {
            var client = new SigningClient(new HttpClient(service), "http://localhost:5000/sign",
                TimeSpan.FromMilliseconds(outageLimitMs), TimeSpan.FromMilliseconds(10));
            var failures = await client.UploadFiles(false, false, [_file]);
            return failures.Length > 0 ? failures : await client.DownloadSignedFiles(false, false, batchTimeoutInSeconds: 30);
        }

        [Test]
        public async Task ServiceRestartsDuringTheUpload_TheSameFileIsSentAgain()
        {
            var service = new RestartingService("upload", "health", "health 503");

            Assert.That(await Sign(service), Is.Empty);
            Assert.That(service.FileIds, Has.Count.EqualTo(2));
            Assert.That(service.FileIds.Distinct().Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task ServiceRestartsWhileSigning_TheClientKeepsAsking()
        {
            Assert.That(await Sign(new RestartingService("poll", "poll 503")), Is.Empty);
        }

        [Test]
        public async Task ServiceIsUnhealthyAtTheStart_TheClientWaits()
        {
            var service = new RestartingService("health 503", "health", "health 503");
            var client = new SigningClient(new HttpClient(service), "http://localhost:5000/sign",
                TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10));

            Assert.That(await client.WaitForService(), Is.True);
        }

        [Test]
        public async Task ServiceThatStaysAway_FailsTheFile()
        {
            var failures = await Sign(new RestartingService([.. Enumerable.Repeat("health", 1000)]), outageLimitMs: 100);

            Assert.That(failures.Single().Message, Does.Contain("health check failed"));
        }
    }
}
