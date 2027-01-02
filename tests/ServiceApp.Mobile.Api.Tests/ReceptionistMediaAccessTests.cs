using RoyalApps.Areas.api.Receptionist;

namespace ServiceApp.Mobile.Api.Tests;

public class ReceptionistMediaAccessTests
{
    [Fact]
    public void StreamGrantIsBoundToTenantAndCall()
    {
        var token = ReceptionistMediaAccess.Issue("tenant-a", "CA_test", "test-secret");
        Assert.True(ReceptionistMediaAccess.Verify("tenant-a", "CA_test", token, "test-secret"));
        Assert.False(ReceptionistMediaAccess.Verify("tenant-b", "CA_test", token, "test-secret"));
        Assert.False(ReceptionistMediaAccess.Verify("tenant-a", "CA_other", token, "test-secret"));
        Assert.False(ReceptionistMediaAccess.Verify("tenant-a", "CA_test", token, "wrong-secret"));
        Assert.False(ReceptionistMediaAccess.Verify("tenant-a", "CA_test", "0." + token.Split('.')[1], "test-secret"));
    }
}
