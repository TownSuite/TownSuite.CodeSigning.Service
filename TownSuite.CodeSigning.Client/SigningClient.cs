using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TownSuite.CodeSigning.Client
{
    internal class SigningClient
    {
        private readonly HttpClient _client;
        private readonly string _url;
        private readonly SemaphoreSlim semaphore = new SemaphoreSlim(4, 4);
        private string batchId;

        private const int UploadAttempts = 5;

        // How long to wait for the service to come back, for example while it restarts.
        private readonly TimeSpan _outageLimit;
        private readonly TimeSpan _retryDelay;
        private readonly object _lock = new();
        private DateTime? _unavailableSince;

        public SigningClient(HttpClient client, string baseUrl, TimeSpan? outageLimit = null, TimeSpan? retryDelay = null)
        {
            _client = client;
            _url = baseUrl;
            _outageLimit = outageLimit ?? TimeSpan.FromMinutes(5);
            _retryDelay = retryDelay ?? TimeSpan.FromSeconds(5);
        }

        private List<(string Id, string FilePath)> TrackedFiles = new();
        private bool batchDetached = false;


        public async Task<(string FailedFile, string Message)[]> UploadFiles(bool quickFail, bool ignoreFailures,
            string[] filepaths, bool detached = false)
        {
            var failedUploads = new List<(string FailedFile, string Message)>();

            if (filepaths == null || filepaths.Length == 0)
            {
                Console.WriteLine("UploadFiles called with empty file list.");
                return failedUploads.ToArray();
            }

            batchId = Guid.NewGuid().ToString();

            var urk = new Uri(_url);
            string url = $"{urk.Scheme}://{urk.Host}:{urk.Port}/sign/batch";
            string firstFile = filepaths.First();
            string lastFile = filepaths.Last();
            var tasks = new List<Task>();

            batchDetached = detached;
            foreach (string filepath in filepaths)
            {
                bool failures = false;
                try
                {
                    if (!await WaitForService())
                    {
                        lock (_lock) failedUploads.Add((filepath, "health check failed"));
                        continue;
                    }


                    // if this is the last file add the X-BatchReady header
                    if (lastFile == filepath)
                    {
                        await Task.WhenAll(tasks);
                        await SendRequest(quickFail, ignoreFailures, failedUploads, filepath, url, batchReady: true);
                    }
                    else if (firstFile == filepath)
                    {
                        await SendRequest(quickFail, ignoreFailures, failedUploads, filepath, url, batchReady: false);
                    }
                    else if (lastFile != filepath)
                    {
                        // if this is not the first or last file, we can send it in parallel
                        tasks.Add(SendRequest(quickFail, ignoreFailures, failedUploads, filepath, url, batchReady: false));
                    }

                }
                catch (Exception)
                {
                    Console.WriteLine($"Failed to sign file: {filepath}");
                    throw;
                }

            }

            return failedUploads.ToArray();
        }

        private static void AddFileExtensionHeader(HttpRequestMessage request, string filepath)
        {
            string extension = Path.GetExtension(filepath);
            if (!string.IsNullOrEmpty(extension))
            {
                request.Headers.Add("X-FileExtension", extension);
            }
        }

        private async Task SendRequest(bool quickFail, bool ignoreFailures, List<(string FailedFile, string Message)> failedUploads,
            string filepath, string url, bool batchReady)
        {
            await semaphore.WaitAsync();
            try
            {
                // Naming the file lets the service recognize it when an upload is sent again after a lost answer.
                string fileId = Guid.NewGuid().ToString();
                string failedOutput = "The signing service could not be reached.";

                for (int attempt = 1; attempt <= UploadAttempts; attempt++)
                {
                    Console.WriteLine($"Uploading file: {filepath}");
                    using var response = await TrySend(() =>
                    {
                        var request = new HttpRequestMessage(HttpMethod.Post, url);
                        request.Headers.Add("X-BatchId", batchId);
                        request.Headers.Add("X-FileId", fileId);
                        if (batchReady) request.Headers.Add("X-BatchReady", "true");
                        if (batchDetached) request.Headers.Add("X-Detached", "true");
                        AddFileExtensionHeader(request, filepath);
                        request.Content = new StreamContent(File.OpenRead(filepath));
                        return request;
                    });

                    if (response is null)
                    {
                        if (await WaitForService()) continue;
                        break;
                    }

                    string body = await response.Content.ReadAsStringAsync();
                    if (response.IsSuccessStatusCode)
                    {
                        lock (_lock) TrackedFiles.Add((body.Replace("\"", ""), filepath));
                        return;
                    }
                    failedOutput = body;
                    break;
                }

                lock (_lock) failedUploads.Add((filepath, failedOutput));
                if (quickFail && !ignoreFailures)
                {
                    Console.WriteLine("Quick fail");
                    Console.WriteLine($"Failed to sign file: {filepath}");
                    Console.WriteLine(failedOutput);
                    Environment.Exit(-1);
                }
            }
            finally
            {
                semaphore.Release();
            }
        }

        /// <summary>
        /// Returns null when the service did not answer: it is down, restarting, or too slow. The
        /// response is read in full here, so a connection lost halfway also counts.
        /// </summary>
        private async Task<HttpResponseMessage?> TrySend(Func<HttpRequestMessage> createRequest)
        {
            using var request = createRequest();
            try
            {
                var response = await _client.SendAsync(request);
                if (response.StatusCode is not (HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout))
                {
                    return response;
                }
                Console.WriteLine($"The signing service is not available: {(int)response.StatusCode}");
                response.Dispose();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Console.WriteLine($"The signing service did not answer: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Waits for a service that is down or unhealthy, up to the outage limit counted from when it was first
        /// seen down, so many files share one wait.
        /// </summary>
        public async Task<bool> WaitForService()
        {
            while (true)
            {
                bool healthy = await HealthCheck();
                lock (_lock)
                {
                    if (healthy)
                    {
                        _unavailableSince = null;
                        return true;
                    }
                    if (_unavailableSince is null)
                    {
                        _unavailableSince = DateTime.UtcNow;
                        Console.WriteLine($"Waiting up to {_outageLimit.TotalMinutes:0.#} minutes for the signing service.");
                    }
                    if (DateTime.UtcNow - _unavailableSince >= _outageLimit)
                    {
                        return false;
                    }
                }
                await Task.Delay(_retryDelay);
            }
        }

        public async Task<(string FailedFile, string Message)[]> DownloadSignedFiles(bool quickFail, bool ignoreFailures,
            int batchTimeoutInSeconds)
        {
            var startTime = DateTime.UtcNow;
            var failedUploads = new List<(string FailedFile, string Message)>();

            int count = 0;
            while ((DateTime.UtcNow - startTime).TotalSeconds < batchTimeoutInSeconds
                && TrackedFiles.Any())
            {
                var results = await DownloadSignedFiles_Internal(quickFail, ignoreFailures, count % 60 == 0);
                failedUploads.AddRange(results.Failures);

                // Remove successfully processed files from TrackedFiles
                foreach (var file in results.GoodFiles)
                {
                    TrackedFiles.Remove(file);
                }
                foreach (var file in results.Failures)
                {
                    var tracked = TrackedFiles.FirstOrDefault(x => x.FilePath == file.FailedFile);
                    if (tracked.FilePath is not null) TrackedFiles.Remove(tracked);
                }
                await Task.Delay(1000);
                count++;
            }

            foreach (var file in TrackedFiles.ToArray())
            {
                string message = $"Timed out after {batchTimeoutInSeconds} seconds waiting for the signing service to return a signed file.";
                failedUploads.Add((file.FilePath, message));
                Console.WriteLine($"Timed out waiting for: {file.FilePath}");
            }
            TrackedFiles.Clear();

            return failedUploads.ToArray();
        }

        public async Task<((string FailedFile, string Message)[] Failures, (string Id, string FilePath)[] GoodFiles)>
            DownloadSignedFiles_Internal(bool quickFail, bool ignoreFailures, bool showPollingMessage)
        {
            var urk = new Uri(_url);
            string url = $"{urk.Scheme}://{urk.Host}:{urk.Port}/sign/batch";
            var goodFiles = new List<(string Id, string FilePath)>();
            var failedUploads = new List<(string FailedFile, string Message)>();

            foreach (var file in TrackedFiles)
            {
                string pollUrl = $"{url}?id={file.Id}";
                if (showPollingMessage)
                {
                    Console.WriteLine($"Polling download for file {file.FilePath}");
                }

                using var response = await TrySend(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, pollUrl);
                    request.Headers.Add("X-BatchId", batchId);
                    if (batchDetached) request.Headers.Add("X-Detached", "true");
                    return request;
                });
                if (response is null)
                {
                    // The service keeps its jobs over a restart, so ask again later instead of failing the batch.
                    break;
                }
                if (response.IsSuccessStatusCode)
                {
                    await using var resultStream = await response.Content.ReadAsStreamAsync();
                    if (batchDetached)
                    {
                        var sigPath = file.FilePath + ".sig";
                        await using (var sigStream = File.Create(sigPath))
                        {
                            await resultStream.CopyToAsync(sigStream);
                        }

                        // Verify the service actually returned a signature before treating this
                        // as success - catches cases like signing silently failing but still
                        // returning a 200 with empty/corrupt content.
                        if (FileHelpers.HasValidDetachedSignature(file.FilePath, sigPath))
                        {
                            goodFiles.Add(file);
                            Console.WriteLine($"Detached signature saved: {sigPath}");
                        }
                        else
                        {
                            const string message = "Downloaded detached signature is missing or invalid.";
                            failedUploads.Add((file.FilePath, message));
                            Console.WriteLine($"Verification failed for: {file.FilePath}");
                            Console.WriteLine(message);

                            if (quickFail && !ignoreFailures)
                            {
                                Console.WriteLine("Quick fail");
                                Console.WriteLine($"Failed to sign file: {file.FilePath}");
                                Console.WriteLine(message);
                                Environment.Exit(-1);
                            }
                        }
                    }
                    else
                    {
                        // Create, not OpenWrite: a shorter download must not keep the end of the file it replaces.
                        await using (var fileStream = File.Create(file.FilePath))
                        {
                            await resultStream.CopyToAsync(fileStream);
                        }

                        if (FileHelpers.HasEmbeddedDigitalSignature(file.FilePath))
                        {
                            goodFiles.Add(file);
                            Console.WriteLine($"Signed file: {file.FilePath}");
                        }
                        else
                        {
                            const string message = "Downloaded file has no digital signature that matches it.";
                            failedUploads.Add((file.FilePath, message));
                            Console.WriteLine($"Verification failed for: {file.FilePath}");
                            Console.WriteLine(message);

                            if (quickFail && !ignoreFailures)
                            {
                                Console.WriteLine("Quick fail");
                                Console.WriteLine($"Failed to sign file: {file.FilePath}");
                                Console.WriteLine(message);
                                Environment.Exit(-1);
                            }
                        }
                    }
                }
                else if ((int)response.StatusCode == 425)
                {
                    // not yet processed
                    continue;
                }
                else
                {
                    var failedOutput = await response.Content.ReadAsStringAsync();
                    failedUploads.Add((file.FilePath, failedOutput));

                    if (quickFail && !ignoreFailures)
                    {
                        Console.WriteLine("Quick fail");
                        Console.WriteLine($"Failed to sign file: {file.FilePath}");
                        Console.WriteLine(failedOutput);
                        Environment.Exit(-1);
                    }
                }
            }

            return (failedUploads.ToArray(), goodFiles.ToArray());
        }

        public async Task<bool> HealthCheck()
        {
            try
            {
                var urk = new Uri(_url);
                string healthCheckUrl = $"{urk.Scheme}://{urk.Host}:{urk.Port}/healthz";

                var response = await _client.GetAsync(healthCheckUrl);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }
                else
                {
                    Console.WriteLine("Health check failed");
                    var failedOutput = await response.Content.ReadAsStringAsync();
                    Console.WriteLine(failedOutput);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Health check failed" + ex.Message);
                return false;
            }

        }
    }
}
