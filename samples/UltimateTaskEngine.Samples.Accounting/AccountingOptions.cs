namespace UltimateTaskEngine.Samples.Accounting;

/// <summary>How to reach the accounting service. Plain settings, so that they can come from configuration.</summary>
/// <remarks>Logins aren't here: see <see cref="AccountingTasks.AddAccountingTasks"/>.</remarks>
public sealed class AccountingOptions
{
    /// <summary>Where the service is, such as <c>https://accounting.example.com/api/</c>.</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>The company whose books are used.</summary>
    public string? CompanyId { get; set; }

    /// <summary>How many invoices to ask for at a time.</summary>
    public int PageSize { get; set; } = 100;

    /// <summary>Reading fails if there are more pages than this, in case the list never ends.</summary>
    public int MaxPages { get; set; } = 1000;

    /// <summary>How long one request may take.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Finds mistakes when the application starts, not when the first task runs.</summary>
    internal void Validate()
    {
        Check(BaseAddress is { IsAbsoluteUri: true, Scheme: "http" or "https" }, $"{nameof(BaseAddress)} must be an http or https address");
        Check(!string.IsNullOrWhiteSpace(CompanyId), $"{nameof(CompanyId)} is missing");
        Check(PageSize >= 1, $"{nameof(PageSize)} must be at least 1");
        Check(MaxPages >= 1, $"{nameof(MaxPages)} must be at least 1");
        Check(Timeout > TimeSpan.Zero, $"{nameof(Timeout)} must be more than 0");

        static void Check(bool isValid, string problem)
        {
            if (!isValid)
            {
                throw new InvalidOperationException($"The accounting settings aren't valid: {problem}.");
            }
        }
    }
}
