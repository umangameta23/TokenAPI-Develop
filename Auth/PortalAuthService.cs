using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenFlow.Api.Contracts;

namespace TokenFlow.Api.Auth;

public sealed record PortalPrincipal(
    Guid UserId,
    string Role,
    Guid? TenantId,
    string DisplayName,
    bool CanExport,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<Guid>? AssignedCounterIds = null)
{
  public IReadOnlyList<Guid> EffectiveCounterIds => AssignedCounterIds ?? Array.Empty<Guid>();
}

public sealed class PortalAuthService
{
  private readonly byte[] _signingKey;

  public PortalAuthService(IConfiguration configuration)
  {
    var secret = configuration["Auth:SigningKey"]
        ?? Environment.GetEnvironmentVariable("TOKENFLOW_AUTH_KEY")
        ?? "dev-only-change-me-in-production-32chars!!";
    _signingKey = Encoding.UTF8.GetBytes(secret);
  }

  public static string HashPassword(string password)
  {
    var salt = RandomNumberGenerator.GetBytes(16);
    var hash = Rfc2898DeriveBytes.Pbkdf2(
        password,
        salt,
        100_000,
        HashAlgorithmName.SHA256,
        32);
    return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
  }

  public static bool VerifyPassword(string password, string storedHash)
  {
    var parts = storedHash.Split(':', 2);
    if (parts.Length != 2) return false;

    var salt = Convert.FromBase64String(parts[0]);
    var expected = Convert.FromBase64String(parts[1]);
    var actual = Rfc2898DeriveBytes.Pbkdf2(
        password,
        salt,
        100_000,
        HashAlgorithmName.SHA256,
        32);

    return CryptographicOperations.FixedTimeEquals(actual, expected);
  }

  public string IssueToken(PortalPrincipal principal)
  {
    var normalized = principal with
    {
      Role = PortalRoles.Normalize(principal.Role),
      AssignedCounterIds = principal.EffectiveCounterIds
    };
    var payloadJson = JsonSerializer.Serialize(normalized);
    var payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
    var sig = ComputeHmac(payloadB64);
    return $"{payloadB64}.{sig}";
  }

  public bool TryParseToken(string? bearerOrToken, out PortalPrincipal? principal)
  {
    principal = null;
    if (string.IsNullOrWhiteSpace(bearerOrToken)) return false;

    var raw = bearerOrToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? bearerOrToken["Bearer ".Length..].Trim()
        : bearerOrToken.Trim();

    var parts = raw.Split('.', 2);
    if (parts.Length != 2) return false;

    var expectedSig = ComputeHmac(parts[0]);
    var actualBytes = Encoding.UTF8.GetBytes(parts[1]);
    var expectedBytes = Encoding.UTF8.GetBytes(expectedSig);
    if (actualBytes.Length != expectedBytes.Length ||
        !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
    {
      return false;
    }

    try
    {
      var json = Encoding.UTF8.GetString(Base64UrlDecode(parts[0]));
      var parsed = JsonSerializer.Deserialize<PortalPrincipal>(json);
      if (parsed is null || parsed.ExpiresAt <= DateTimeOffset.UtcNow)
        return false;

      principal = parsed with
      {
        Role = PortalRoles.Normalize(parsed.Role),
        AssignedCounterIds = parsed.EffectiveCounterIds
      };
      return true;
    }
    catch
    {
      return false;
    }
  }

  private string ComputeHmac(string data)
  {
    using var hmac = new HMACSHA256(_signingKey);
    return Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(data)));
  }

  private static string Base64UrlEncode(byte[] bytes) =>
      Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  private static byte[] Base64UrlDecode(string input)
  {
    var padded = input.Replace('-', '+').Replace('_', '/');
    switch (padded.Length % 4)
    {
      case 2: padded += "=="; break;
      case 3: padded += "="; break;
    }
    return Convert.FromBase64String(padded);
  }
}