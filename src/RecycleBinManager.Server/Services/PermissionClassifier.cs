using System.ComponentModel;
using System.Security;

namespace RecycleBinManager.Server.Services;

public sealed class RecycleBinSecurityException : UnauthorizedAccessException
{
    public RecycleBinSecurityException(string message) : base(message) { }
}

public static class PermissionClassifier
{
    public const int ErrorAccessDenied = 5;
    public const int ErrorInvalidOwner = 1307;
    public const int ErrorPrivilegeNotHeld = 1314;

    public static bool IsPermissionError(Exception? exception)
    {
        var current = exception;
        while (current is not null)
        {
            if (current is RecycleBinSecurityException)
                return false;

            if (current is UnauthorizedAccessException or SecurityException)
                return true;

            if (current is Win32Exception w32 &&
                w32.NativeErrorCode is ErrorAccessDenied or ErrorPrivilegeNotHeld or ErrorInvalidOwner)
            {
                return true;
            }

            if (current is IOException ioEx)
            {
                int win32Code = ioEx.HResult & 0xFFFF;
                if (ioEx.HResult == unchecked((int)0x80070005) ||
                    win32Code is ErrorAccessDenied or ErrorPrivilegeNotHeld)
                {
                    return true;
                }
            }

            current = current.InnerException;
        }

        return false;
    }

    public static bool RequiresElevation(Exception? exception, bool isAdministrator)
    {
        return !isAdministrator && IsPermissionError(exception);
    }
}
