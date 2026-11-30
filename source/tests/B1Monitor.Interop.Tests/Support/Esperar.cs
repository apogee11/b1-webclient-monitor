namespace B1Monitor.Interop.Tests.Support;

public static class Esperar
{
    public static async Task HastaAsync(Func<Task<bool>> condicion, string que, int segundos = 25)
    {
        var limite = DateTime.UtcNow.AddSeconds(segundos);
        while (DateTime.UtcNow < limite)
        {
            if (await condicion())
            {
                return;
            }
            await Task.Delay(200);
        }
        Assert.Fail("Tiempo agotado esperando: " + que);
    }
}
