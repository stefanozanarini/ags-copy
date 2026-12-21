using AgsCopy.Core.Models;

namespace AgsCopy.Core.Tests;

public class SharedAccountTests
{
    private static JobEndpoint Share(string path, string? user = null) => new()
    {
        Path = path,
        Credential = user == null ? null : new StoredCredential { UserName = user, ProtectedPassword = "blob-" + user },
    };

    private static CopyJob Job() => new()
    {
        Source = Share(@"\\nas1\legal", "agscopy"),
        ExtraSources = [Share(@"\\NAS1\opbck-b2b"), Share(@"\\nas2\other"), Share(@"C:\Data")],
        Destination = Share(@"\\backup\nasbck", "writer"),
        ExtraDestinations = [Share(@"\\backup\second")],
    };

    [Fact]
    public void A_share_without_an_account_takes_the_one_of_its_server()
    {
        var job = Job();
        Assert.Same(job.Source, job.AccountLender(job.ExtraSources[0]));
        Assert.Same(job.Destination, job.AccountLender(job.ExtraDestinations[0]));
        Assert.Null(job.AccountLender(job.ExtraSources[1])); // no folder on nas2 has one
        Assert.Null(job.AccountLender(job.ExtraSources[2])); // local
        Assert.Null(job.AccountLender(job.Source)); // has its own
    }

    [Fact]
    public void The_run_copy_has_the_accounts_and_the_job_stays_as_saved()
    {
        var job = Job();
        var run = job.WithSharedAccounts();
        Assert.Equal("agscopy", run.ExtraSources[0].Credential!.UserName);
        Assert.Equal("blob-agscopy", run.ExtraSources[0].Credential!.ProtectedPassword);
        Assert.Equal("writer", run.ExtraDestinations[0].Credential!.UserName);
        Assert.Null(run.ExtraSources[1].Credential);
        Assert.Null(job.ExtraSources[0].Credential);
        Assert.Null(job.ExtraDestinations[0].Credential);

        var plain = new CopyJob { Source = Share(@"\\nas1\a", "u"), Destination = Share(@"D:\x") };
        Assert.Same(plain, plain.WithSharedAccounts());
    }
}
