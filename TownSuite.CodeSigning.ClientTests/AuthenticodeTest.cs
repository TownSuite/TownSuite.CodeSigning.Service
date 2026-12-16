using System.Text.Json;
using TownSuite.CodeSigning.Client;

namespace TownSuite.CodeSigning.ClientTests
{
    [TestFixture]
    public class AuthenticodeTest
    {
        private string _tempDir;
        private string _file;
        private byte[] _signed;
        private int _directoryEntry;
        private int _signatureStart;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Directory.CreateTempSubdirectory().FullName;
            _file = Path.Combine(_tempDir, "app.dll");
            _signed = File.ReadAllBytes(TestAsset("test_already_signed.dll"));
            int optionalHeader = BitConverter.ToInt32(_signed, 60) + 24;
            _directoryEntry = optionalHeader + (BitConverter.ToUInt16(_signed, optionalHeader) == 0x20B ? 144 : 128);
            _signatureStart = BitConverter.ToInt32(_signed, _directoryEntry);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_tempDir, true);

        private static string TestAsset(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, name);

        private SignatureStatus StatusOf(byte[] content)
        {
            File.WriteAllBytes(_file, content);
            return Authenticode.GetStatus(_file);
        }

        private byte[] Changed(int at)
        {
            var changed = (byte[])_signed.Clone();
            changed[at] ^= 1;
            return changed;
        }

        [Test]
        public void SignedFile_IsSigned() => Assert.That(StatusOf(_signed), Is.EqualTo(SignatureStatus.Signed));

        [Test]
        public void UnsignedFile_IsNotSigned() =>
            Assert.That(Authenticode.GetStatus(TestAsset("test_unsigned.dll")), Is.EqualTo(SignatureStatus.NotSigned));

        [Test]
        public void SignatureRemoved_IsNotSigned()
        {
            byte[] unsigned = _signed[.._signatureStart];
            Array.Clear(unsigned, _directoryEntry, 8);

            Assert.That(StatusOf(unsigned), Is.EqualTo(SignatureStatus.NotSigned));
        }

        [Test]
        public void ByteChangedAfterSigning_IsHashMismatch()
        {
            Assert.That(StatusOf(Changed(_signatureStart / 2)), Is.EqualTo(SignatureStatus.HashMismatch));
            Assert.That(StatusOf(Changed(_signatureStart - 1)), Is.EqualTo(SignatureStatus.HashMismatch));
        }

        [Test]
        public void BytesAddedAfterTheSignature_AreHashMismatch() =>
            Assert.That(StatusOf([.. _signed, 0, 0, 0, 0, 0, 0, 0, 1]), Is.EqualTo(SignatureStatus.HashMismatch));

        [Test]
        public void DamagedSignature_IsHashMismatch()
        {
            Assert.That(StatusOf(Changed(_signatureStart + 8)), Is.EqualTo(SignatureStatus.HashMismatch));
            Assert.That(StatusOf(_signed[..(_signatureStart + 100)]), Is.EqualTo(SignatureStatus.HashMismatch));
        }

        [TestCase(0)]
        [TestCase(100)]
        public void NotAPeFile_IsUnsupported(int length) =>
            Assert.That(StatusOf(new byte[length]), Is.EqualTo(SignatureStatus.Unsupported));

        [Test]
        public void FileChangedAfterSigning_IsSignedAgain()
        {
            File.WriteAllBytes(_file, Changed(_signatureStart / 2));

            Assert.That(FileHelpers.CreateFileList(["app.dll"], _tempDir, isDetached: false), Is.EqualTo(new[] { _file }));
        }

        [Test]
        public void UpperCaseExtension_IsListedForSigning()
        {
            string file = Path.Combine(_tempDir, "APP.DLL");
            File.Copy(TestAsset("test_unsigned.dll"), file);

            Assert.That(FileHelpers.CreateFileList(["APP.DLL"], _tempDir, isDetached: false), Is.EqualTo(new[] { file }));
        }

        [Test]
        public void VersionOwner_IsReadFromTheVersionResource()
        {
            string client = typeof(Authenticode).Assembly.Location;

            var owner = Authenticode.GetVersionOwner(client);

            Assert.That(owner.Company, Is.EqualTo("TownSuite Municipal Software Inc."));
            Assert.That(owner.Product, Is.EqualTo("TownSuite Code Signing"));
            Assert.That(owner.Copyright, Does.StartWith("Copyright © TownSuite"));
        }

        [Test]
        public void VersionOwner_OfAFileThatIsNotPe_IsEmpty()
        {
            File.WriteAllBytes(_file, new byte[100]);

            Assert.That(Authenticode.GetVersionOwner(_file), Is.EqualTo(new VersionOwner(null, null, null)));
        }

        [Test]
        public void Report_HasOneLinePerFileInOrder()
        {
            File.WriteAllBytes(_file, _signed);
            string unsigned = TestAsset("test_unsigned.dll");
            var output = new StringWriter();

            SignatureReport.Write([unsigned, _file, unsigned], output);

            var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement)
                .Select(row => (row.GetProperty("path").GetString(), row.GetProperty("status").GetString()));
            Assert.That(lines, Is.EqualTo(new[] { (unsigned, "NotSigned"), (_file, "Signed") }));
        }
    }
}
