namespace TownSuite.CodeSigning.Service
{
    /// <summary>
    /// Streams a signing result and removes it once all of it was read. After a broken download it
    /// stays, so the client can ask again; CleanerService removes what nobody comes back for.
    /// </summary>
    public class TempFileStream : FileStream
    {
        private readonly DirectoryInfo? _dir;
        private readonly string _workingFile;

        public TempFileStream(string workingFile, DirectoryInfo? directoryToRemove)
            : base(workingFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
        {
            _workingFile = workingFile;
            _dir = directoryToRemove;
        }

        public override async ValueTask DisposeAsync()
        {
            bool wasRead = CanRead && Position == Length;
            await base.DisposeAsync();
            if (wasRead)
            {
                File.Delete(_workingFile);
                _dir?.Delete(true);
            }
        }
    }
}
