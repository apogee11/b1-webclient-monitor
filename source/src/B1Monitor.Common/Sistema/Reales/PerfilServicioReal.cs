using System.Runtime.InteropServices;
using B1Monitor.Common.Validacion;
using Microsoft.Win32;

namespace B1Monitor.Common.Sistema.Reales;

/// <summary>
/// Borra el perfil de la cuenta virtual (<c>NT SERVICE\nombre</c>) con la API de Windows <c>DeleteProfile</c> (carpeta y entrada de
/// <c>ProfileList</c> a la vez). Solo para servicios cuyo nombre empieza por «Seidor» o «TestSeidor»: nunca toca perfiles de SAP.
/// </summary>
public sealed class PerfilServicioReal : IPerfilServicio
{
    private const string ClaveProfileList = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    public bool Eliminar(string nombreServicio)
    {
        if (!ValidadorRespuestas.NombreServicioValido(nombreServicio))
        {
            throw new ArgumentException($"Service name not allowed: '{nombreServicio}'. It must start with Seidor or TestSeidor.", nameof(nombreServicio));
        }
        var carpeta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "ServiceProfiles", nombreServicio);
        using var lista = Registry.LocalMachine.OpenSubKey(ClaveProfileList);
        if (lista is null)
        {
            return false;
        }
        foreach (var sid in lista.GetSubKeyNames())
        {
            using var perfil = lista.OpenSubKey(sid);
            if (perfil?.GetValue("ProfileImagePath") is string ruta && ruta.Equals(carpeta, StringComparison.OrdinalIgnoreCase) && sid.StartsWith("S-1-5-80-", StringComparison.Ordinal))
            {
                if (!DeleteProfile(sid, null, null))
                {
                    throw new InvalidOperationException($"Could not delete the profile of the virtual account {nombreServicio} (error {Marshal.GetLastWin32Error()}).");
                }
                return true;
            }
        }
        return false;
    }

    [DllImport("userenv.dll", EntryPoint = "DeleteProfileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteProfile(string sidString, string? profilePath, string? computerName);
}
