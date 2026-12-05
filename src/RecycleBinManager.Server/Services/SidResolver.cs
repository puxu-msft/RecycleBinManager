using System.Collections.Concurrent;
using System.Security.Principal;

namespace RecycleBinManager.Server.Services;

public interface ISidResolver
{
    (string? AccountName, bool IsResolved) ResolveSid(string sid);
    bool IsCurrentProcessAdministrator();
    string GetCurrentUserName();
}

public sealed class WindowsSidResolver : ISidResolver
{
    private readonly ConcurrentDictionary<string, (string? AccountName, bool IsResolved)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    // Process token elevation and identity are invariant for the lifetime of the process.
    private readonly Lazy<bool> _isAdministrator = new(ComputeIsCurrentProcessAdministrator);
    private readonly Lazy<string> _currentUserName = new(ComputeCurrentUserName);

    public (string? AccountName, bool IsResolved) ResolveSid(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
            return (null, false);

        return _cache.GetOrAdd(sid, static key =>
        {
            try
            {
                var identifier = new SecurityIdentifier(key);
                var ntAccount = (NTAccount)identifier.Translate(typeof(NTAccount));
                return (ntAccount.Value, true);
            }
            catch
            {
                return (null, false);
            }
        });
    }

    public bool IsCurrentProcessAdministrator() => _isAdministrator.Value;

    public string GetCurrentUserName() => _currentUserName.Value;

    private static bool ComputeIsCurrentProcessAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeCurrentUserName()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }
        catch
        {
            return Environment.UserName;
        }
    }
}
