using System.Security.Cryptography;
using System.Text;

namespace Beacon.Server.Security;

/// <summary>
/// One-time token for creating the first administrator. It lives in the protected data directory, so only
/// someone with access to the server can claim a new installation.
/// </summary>
public sealed class SetupToken(ServerOptions options)
{
    public string FilePath { get; } = Path.Combine(options.DataDirectory, "setup-token.txt");

    public void Create()
    {
        if (!File.Exists(FilePath)) File.WriteAllText(FilePath, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
    }

    public bool Matches(string? candidate) =>
        candidate is not null && File.Exists(FilePath) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(candidate.Trim()), Encoding.UTF8.GetBytes(File.ReadAllText(FilePath).Trim()));

    public void Delete() => File.Delete(FilePath);
}
