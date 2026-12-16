using Microsoft.VisualBasic;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace TownSuite.CodeSigning.Service
{
    public class Signer : ISigner
    {
        readonly Settings _settings;
        readonly StringBuilder msg = new StringBuilder();

        // signtool's stdout and stderr are drained on two separate threadpool threads, so every
        // touch of msg has to be synchronized. StringBuilder is not thread-safe: concurrent
        // appends corrupt its internal chunk list and throw "Destination is too short" out of
        // AsyncStreamReader, which rethrows on a threadpool thread and takes the process down.
        readonly object _msgLock = new object();

        readonly ILogger _logger;

        // Held separately from the settings so a caller can sign with a variant of
        // the configured arguments. The readiness canary signs without timestamping so it does
        // not depend on the timestamp authority; see SigningHealthCheck.
        readonly string _signToolOptions;

        // Windows refuses a command line over 32,767 characters, and cmd.exe one over 8,191, which
        // counts when SignToolPath is a script. Shorter commands also time out sooner.
        private const int MaxCommandLineLength = 8000;

        public Signer(Settings settings, ILogger logger)
            : this(settings, logger, settings.SignToolOptions)
        {
        }

        public Signer(Settings settings, ILogger logger, string signToolOptions)
        {
            _settings = settings;
            _logger = logger;
            _signToolOptions = signToolOptions;
        }

        private void AppendMessage(string line)
        {
            lock (_msgLock)
            {
                msg.AppendLine(line);
            }
        }

        private string MessageSnapshot()
        {
            lock (_msgLock)
            {
                return msg.ToString();
            }
        }

        /// <summary>
        /// Signs the files, with more than one signtool command when they do not fit on one. Stops at
        /// the first command that fails; the message is the output of the last command that ran.
        /// </summary>
        public async Task<(bool IsSigned, string Message)> SignAsync(string workingDir, string[] files)
        {
            (bool IsSigned, string Message) result = default;
            foreach (string[] commandFiles in SplitIntoCommands(files))
            {
                result = await RunSignToolAsync(workingDir, commandFiles);
                if (!result.IsSigned)
                {
                    break;
                }
            }
            return result;
        }

        /// <summary>Always at least one command, so that a batch without files still fails.</summary>
        private IEnumerable<string[]> SplitIntoCommands(string[] files)
        {
            int available = MaxCommandLineLength - _settings.SignToolPath.Length - GetArguments([]).Length;
            var command = new List<string>();
            int length = 0;
            foreach (string file in files)
            {
                if (command.Count > 0 && length + file.Length + 1 > available)
                {
                    yield return command.ToArray();
                    command.Clear();
                    length = 0;
                }
                command.Add(file);
                length += file.Length + 1;
            }
            yield return command.ToArray();
        }

        private string GetArguments(string[] files)
        {
            string options = files.Length == 1
                ? _signToolOptions.Replace("{FilePath}", files[0])
                : _signToolOptions.Replace("\"{FilePath}\"", string.Join(" ", files));
            return options.Replace("{BaseDirectory}", AppContext.BaseDirectory + System.IO.Path.DirectorySeparatorChar);
        }

        private async Task<(bool IsSigned, string Message)> RunSignToolAsync(string workingDir, string[] files)
        {
            lock (_msgLock)
            {
                msg.Clear();
            }

            using var timeout = new CancellationTokenSource(_settings.SigntoolTimeoutInMs * files.Length);

            using var p = new System.Diagnostics.Process();
            p.StartInfo.FileName = _settings.SignToolPath;
            p.StartInfo.Arguments = GetArguments(files);
            p.StartInfo.WorkingDirectory = workingDir;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.ErrorDialog = false;
            p.StartInfo.CreateNoWindow = true;
            p.StartInfo.RedirectStandardError = true;
            p.StartInfo.RedirectStandardOutput = true;

            p.Start();

            // see https://stackoverflow.com/questions/5693191/c-sharp-run-multiple-non-blocking-external-programs-in-parallel/5695109#5695109
            p.ErrorDataReceived += process_ErrorDataReceived;
            p.OutputDataReceived += process_OutputDataReceived;

            p.BeginErrorReadLine();
            p.BeginOutputReadLine();


            try
            {
                await p.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // WaitForExitAsync throws on cancellation, so the kill has to happen here.
                // Without it a wedged signtool is left running and its handles leak.
                AppendMessage("signtool timeout reached. Cancelling code signing attempt.");
                _logger.LogWarning(MessageSnapshot());
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "signtool process exit failure");
                }

                return (false, MessageSnapshot());
            }

            var output = MessageSnapshot();
            _logger.LogInformation($"SignToolInternal ExitCode: {p.ExitCode}, Message: {output}");

            return (p.ExitCode == 0, output);
        }

        public string? FindResultFile(DirectoryInfo workingFolder, string id)
        {
            return workingFolder.GetFiles($"{id}.workingfile*")
                .Where(f => !WorkingFolderMarkers.IsMarker(f.Name))
                .OrderBy(f => f.Name.Length)
                .Select(f => f.FullName)
                .FirstOrDefault();
        }

        private void process_ErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (e.Data != null)
            {
                AppendMessage($"SignToolInternal StandardError: {e.Data}");
            }
        }

        private void process_OutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (e.Data != null)
            {
                AppendMessage($"SignToolInternal StandardOutput: {e.Data}");
            }
        }

    }
}
