using Xunit;

// El arnés A/B (ParidadAbTests) compara dos backends con relojes reales; con otras clases corriendo en paralelo
// (CPU saturada, purgas, SQLite) un salto de segundo/minuto entre las dos peticiones lo descuadra. Se serializa todo.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
