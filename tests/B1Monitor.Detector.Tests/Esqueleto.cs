namespace B1Monitor.Detector.Tests;

public class Esqueleto
{
    [Fact]
    public void ElContratoEmpiezaEnLaVersion1() => Assert.Equal(1, B1Monitor.Contracts.ContratoVersion.Actual);
}
