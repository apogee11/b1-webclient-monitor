namespace B1Monitor.Parity.Tests;

public class Esqueleto
{
    [Fact]
    public void ElContratoEmpiezaEnLaVersion1() => Assert.Equal(1, B1Monitor.Contracts.ContratoVersion.Actual);
}
