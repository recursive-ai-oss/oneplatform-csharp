namespace OnePlatform.Shell;

/// <summary>Why a lasting grant to a picked item could not be kept or used.</summary>
public enum PersistedAccessProblem
{
    /// <summary>The system no longer holds a grant for the address: the app gave it back, the user revoked it, the app was reinstalled, or the system dropped the oldest ones to stay under its cap.</summary>
    Revoked,

    /// <summary>The grant is intact but the file or folder is gone, moved or its storage is not mounted.</summary>
    NotFound,

    /// <summary>The system's limit on lasting grants was reached when the item was picked (Android keeps 128 per app before Android 11, 512 after). Give some back with <see cref="MobileShell.ForgetAsync(string)"/>.</summary>
    LimitReached,

    /// <summary>The provider that owns the document does not offer lasting grants.</summary>
    NotSupported,

    /// <summary>The address is not one this platform produced, or it is damaged.</summary>
    Invalid,
}

/// <summary>Thrown by <see cref="MobileShell.ReopenAsync"/> when a saved address can no longer be opened.</summary>
public sealed class PersistedAccessException : IOException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="address">The address that was tried.</param>
    /// <param name="problem">Why it failed.</param>
    /// <param name="detail">What the system said, or null.</param>
    public PersistedAccessException(string address, PersistedAccessProblem problem, string? detail = null)
        : base(Describe(problem, detail))
    {
        Address = address;
        Problem = problem;
    }

    /// <summary>The address that was tried.</summary>
    public string Address { get; }

    /// <summary>Why it failed.</summary>
    public PersistedAccessProblem Problem { get; }

    private static string Describe(PersistedAccessProblem problem, string? detail)
    {
        var text = problem switch
        {
            PersistedAccessProblem.Revoked => "the system no longer holds access to this item; ask the user to pick it again",
            PersistedAccessProblem.NotFound => "the item is gone or its storage is not available",
            PersistedAccessProblem.LimitReached => "the system's limit on lasting grants was reached",
            PersistedAccessProblem.NotSupported => "the provider of this item does not offer lasting grants",
            _ => "the address is not a saved item address of this platform",
        };
        return detail is { Length: > 0 } ? text + " (" + detail + ")" : text;
    }
}
