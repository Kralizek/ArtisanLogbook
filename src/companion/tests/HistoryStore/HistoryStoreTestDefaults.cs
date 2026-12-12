using NUnit.Framework;

/// <summary>
/// Stores created by tests keep a bounded but generous close: the production five-second bound is a shutdown policy,
/// not a performance assertion, and DuckDB's flush on close can exceed it on a loaded CI file system. Tests of the
/// bound itself pass an explicit grace period.
/// </summary>
[SetUpFixture]
public sealed class HistoryStoreTestDefaults
{
    [OneTimeSetUp]
    public void WidenShutdownGracePeriod() =>
        ArtisanLogbook.HistoryStore.HistoryStore.DefaultShutdownGracePeriod = TimeSpan.FromSeconds(60);
}
