using System.Formats.Asn1;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;

namespace TownSuite.CodeSigning.Client;

public enum SignatureStatus
{
    /// <summary>Carries an embedded signature that matches the file.</summary>
    Signed,
    NotSigned,
    /// <summary>Carries a signature, but the file or the signature was changed afterwards.</summary>
    HashMismatch,
    /// <summary>Not a PE file (exe, dll, sys, ocx), so its signature cannot be read here.</summary>
    Unsupported
}

public record VersionOwner(string? Company, string? Product, string? Copyright);

/// <summary>
/// Reads the embedded Authenticode signature and the version resource of PE files on any OS.
/// </summary>
public static class Authenticode
{
    private const int CertificateTableIndex = 4;
    private const int VersionResourceType = 16;
    private const ushort PkcsSignedData = 2;

    /// <summary>
    /// Proves integrity, not trust: it does not check who signed the file or whether the certificate
    /// is trusted, expired or revoked, and it ignores the timestamp. A signature Windows keeps in a catalog is not seen.
    /// </summary>
    public static SignatureStatus GetStatus(string path)
    {
        using var file = File.OpenRead(path);
        PEHeaders headers;
        try
        {
            headers = new PEHeaders(file);
        }
        catch (BadImageFormatException)
        {
            return SignatureStatus.Unsupported;
        }
        if (headers.PEHeader is not { } header)
        {
            return SignatureStatus.Unsupported;
        }
        if (header.NumberOfRvaAndSizes <= CertificateTableIndex)
        {
            return SignatureStatus.NotSigned;
        }

        // Unlike the other directories, this one holds a file offset, not an RVA.
        long start = (uint)header.CertificateTableDirectory.RelativeVirtualAddress;
        long size = (uint)header.CertificateTableDirectory.Size;
        if (start == 0 || size == 0)
        {
            return SignatureStatus.NotSigned;
        }

        long checksum = headers.PEHeaderStartOffset + 64;
        long directoryEntry = headers.PEHeaderStartOffset + (header.Magic == PEMagic.PE32Plus ? 144 : 128);
        if (start < directoryEntry + 8 || size <= 8 || start + size > file.Length)
        {
            return SignatureStatus.HashMismatch;
        }

        // WIN_CERTIFICATE: dwLength, wRevision, wCertificateType, then the signature.
        file.Position = start;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        long length = reader.ReadUInt32();
        reader.ReadUInt16();
        if (reader.ReadUInt16() != PkcsSignedData || length <= 8 || length > size)
        {
            return SignatureStatus.HashMismatch;
        }

        try
        {
            var (algorithm, signedDigest) = ReadSignedDigest(reader.ReadBytes((int)(length - 8)));

            // Signing writes the checksum, the directory entry and the signature itself, so the digest skips them.
            using var hash = IncrementalHash.CreateHash(algorithm);
            Append(hash, file, 0, checksum);
            Append(hash, file, checksum + 4, directoryEntry);
            Append(hash, file, directoryEntry + 8, start);
            Append(hash, file, start + size, file.Length);
            return hash.GetHashAndReset().AsSpan().SequenceEqual(signedDigest)
                ? SignatureStatus.Signed
                : SignatureStatus.HashMismatch;
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException)
        {
            return SignatureStatus.HashMismatch;
        }
    }

    /// <summary>
    /// Who the version resource says the file belongs to. FileVersionInfo cannot read this from a
    /// native file off Windows.
    /// </summary>
    public static VersionOwner GetVersionOwner(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            byte[] version = ReadVersionResource(pe);
            return new VersionOwner(
                ReadVersionString(version, "CompanyName"),
                ReadVersionString(version, "ProductName"),
                ReadVersionString(version, "LegalCopyright"));
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentOutOfRangeException)
        {
            return new VersionOwner(null, null, null);
        }
    }

    /// <summary>Returns the digest the signer recorded for the file, once the signature over it has been checked.</summary>
    private static (HashAlgorithmName Algorithm, byte[] Digest) ReadSignedDigest(byte[] certificate)
    {
        // The entry is padded to eight bytes; only the first value in it is the signature.
        AsnDecoder.ReadEncodedValue(certificate, AsnEncodingRules.BER, out _, out _, out int signatureLength);
        var cms = new SignedCms();
        cms.Decode(certificate.AsSpan(0, signatureLength).ToArray());
        if (cms.SignerInfos.Count == 0)
        {
            throw new CryptographicException("The signature has no signer.");
        }
        // Each signer, not cms.CheckSignature: that also checks the timestamps, and .NET rejects some old valid ones.
        foreach (var signer in cms.SignerInfos)
        {
            signer.CheckSignature(verifySignatureOnly: true);
        }

        // SpcIndirectDataContent: what was signed, then the digest of the file.
        var content = new AsnReader(cms.ContentInfo.Content, AsnEncodingRules.BER).ReadSequence();
        content.ReadEncodedValue();
        var digestInfo = content.ReadSequence();
        string algorithm = digestInfo.ReadSequence().ReadObjectIdentifier();
        return (algorithm switch
        {
            "1.3.14.3.2.26" => HashAlgorithmName.SHA1,
            "2.16.840.1.101.3.4.2.1" => HashAlgorithmName.SHA256,
            "2.16.840.1.101.3.4.2.2" => HashAlgorithmName.SHA384,
            "2.16.840.1.101.3.4.2.3" => HashAlgorithmName.SHA512,
            _ => throw new CryptographicException($"Unknown digest algorithm {algorithm}.")
        }, digestInfo.ReadOctetString());
    }

    private static void Append(IncrementalHash hash, FileStream file, long from, long to)
    {
        file.Position = from;
        var buffer = new byte[81920];
        for (long left = to - from; left > 0;)
        {
            int read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (read == 0)
            {
                throw new EndOfStreamException();
            }
            hash.AppendData(buffer, 0, read);
            left -= read;
        }
    }

    private static byte[] ReadVersionResource(PEReader pe)
    {
        if (pe.PEHeaders.PEHeader is not { } header || header.ResourceTableDirectory.Size == 0)
        {
            return [];
        }

        // Type, then name, then language; each entry is an id and an offset, whose top bit marks a subdirectory.
        int root = header.ResourceTableDirectory.RelativeVirtualAddress;
        int directory = 0;
        for (int level = 0; level < 3; level++)
        {
            var table = pe.GetSectionData(root + directory).GetReader();
            table.Offset = 12;
            int entries = table.ReadUInt16() + table.ReadUInt16();
            uint target = 0;
            for (int i = 0; i < entries && target == 0; i++)
            {
                uint id = table.ReadUInt32();
                uint offset = table.ReadUInt32();
                if (level > 0 || id == VersionResourceType)
                {
                    target = offset;
                }
            }
            if (target == 0)
            {
                return [];
            }
            directory = (int)(target & 0x7FFFFFFF);
        }

        var data = pe.GetSectionData(root + directory).GetReader();
        int address = data.ReadInt32();
        int size = data.ReadInt32();
        return pe.GetSectionData(address).GetReader().ReadBytes(size);
    }

    private static string? ReadVersionString(byte[] version, string key)
    {
        byte[] name = Encoding.Unicode.GetBytes(key + "\0");
        int at = version.AsSpan().IndexOf(name);
        if (at < 0)
        {
            return null;
        }

        // The value is aligned to four bytes and ends with a zero character.
        int from = (at + name.Length + 3) & ~3;
        int to = from;
        while (to + 1 < version.Length && (version[to] != 0 || version[to + 1] != 0))
        {
            to += 2;
        }
        return from >= version.Length ? null : Encoding.Unicode.GetString(version, from, to - from);
    }
}
