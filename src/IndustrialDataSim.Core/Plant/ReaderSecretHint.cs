namespace IndustrialDataSim.Core.Plant;

/// <summary>
/// Where a Connect spec tells people to find the read-only login's password. The password
/// itself is never written into a spec: the spec only says where the deployment keeps it.
/// That place differs per deployment (the Mini keeps it in <c>~/plant-simulator/config/postgres.env</c>,
/// the setup guide suggests <c>~/flow-data-simulator/config/postgres.env</c>), so it is set with
/// <see cref="Variable"/>; without it the spec uses <see cref="Default"/>, which names no path.
/// </summary>
public static class ReaderSecretHint
{
    /// <summary>The environment variable read by the web container and the CLI.</summary>
    public const string Variable = "FLOWSIM_READER_SECRET_HINT";

    /// <summary>The wording used when <see cref="Variable"/> is not set or not usable.</summary>
    public const string Default = "the deployment's private Postgres env file (FLOWSIM_READER_PASSWORD)";

    /// <summary>A hint longer than this is not used (it goes into one Markdown table cell).</summary>
    public const int MaxLength = 200;

    /// <summary>
    /// Why <paramref name="configured"/> cannot be used, or null when it can. A hint must be one
    /// line of at most <see cref="MaxLength"/> characters without <c>|</c> (it sits in a Markdown
    /// table cell), and must not contain the reader password when that is known to the process
    /// (<paramref name="readerPassword"/>): the hint says where the secret is, never what it is.
    /// The reason never repeats the hint, which might hold the secret.
    /// </summary>
    public static string? Problem(string configured, string? readerPassword)
    {
        if (configured.Length > MaxLength) return $"it is longer than {MaxLength} characters";
        if (configured.Any(char.IsControl)) return "it is not a single line of text";
        if (configured.Contains('|')) return "it contains '|', which would break the spec's settings table";
        if (readerPassword is { Length: > 0 } && configured.Contains(readerPassword, StringComparison.Ordinal))
            return "it contains the reader password; it must only say where the password is kept";
        return null;
    }

    /// <summary>
    /// The hint to use: <paramref name="configured"/> trimmed when it is set and usable,
    /// otherwise <see cref="Default"/>.
    /// </summary>
    public static string Resolve(string? configured, string? readerPassword = null)
    {
        if (string.IsNullOrWhiteSpace(configured)) return Default;
        string trimmed = configured.Trim();
        return Problem(trimmed, readerPassword) is null ? trimmed : Default;
    }

    /// <summary><see cref="Resolve"/> of <see cref="Variable"/>, checked against FLOWSIM_READER_PASSWORD when the process has it.</summary>
    public static string FromEnvironment() =>
        Resolve(Environment.GetEnvironmentVariable(Variable), Environment.GetEnvironmentVariable("FLOWSIM_READER_PASSWORD"));

    /// <summary>The JSON spec's <c>database.password</c> entry.</summary>
    public static string JsonEntry(string? hint) => $"See {hint ?? Default}. Never copy the password into specs or tickets.";

    /// <summary>The Markdown spec's Password row.</summary>
    public static string MarkdownRow(string? hint) => $"| Password | In {hint ?? Default}. Never paste it into specs or tickets. |";
}
