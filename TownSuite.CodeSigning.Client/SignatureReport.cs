using System.Text.Json;

namespace TownSuite.CodeSigning.Client;

/// <summary>Writes one line of JSON per file. The serializer escapes non-ASCII, so any console code page is safe.</summary>
public static class SignatureReport
{
    public static void Write(IEnumerable<string> files, TextWriter output)
    {
        var lines = files.Distinct().AsParallel().AsOrdered().Select(path =>
        {
            var owner = Authenticode.GetVersionOwner(path);
            return JsonSerializer.Serialize(new
            {
                path,
                status = Authenticode.GetStatus(path).ToString(),
                company = owner.Company,
                product = owner.Product,
                copyright = owner.Copyright
            });
        });
        foreach (string line in lines)
        {
            output.WriteLine(line);
        }
    }
}
