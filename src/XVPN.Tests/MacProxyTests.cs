namespace XVPN.Tests;

public class MacProxyTests
{
    [Xunit.Fact]
    public void MacProxyRespectsPacAndExternalChanges() => Mac.MacProxyDriver.SelfTest();
}
