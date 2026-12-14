using System.Text;
using Tizen.Security.SecureRepository;

namespace FrameTV.App;

internal sealed class Secrets : ISecretStore
{
    public string? Read(string alias)
    {
        ValidateAlias(alias);
        if (!Aliases().Contains(alias, StringComparer.Ordinal)) return null;
        byte[] bytes = DataManager.Get(alias, null);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    public string Create(string secret)
    {
        if (secret.Length == 0) throw new ArgumentException("Empty credential");
        string alias = CredentialReference.Prefix + Guid.NewGuid().ToString("N");
        byte[] bytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            DataManager.Save(alias, bytes, new Policy { Extractable = true });
            byte[] check = DataManager.Get(alias, null);
            try
            {
                if (!check.SequenceEqual(bytes)) throw new IOException("Secure storage readback failed");
            }
            finally { Array.Clear(check, 0, check.Length); }
            return alias;
        }
        catch
        {
            try { Manager.RemoveAlias(alias); } catch { /* Reclaim after the next successful commit. */ }
            throw;
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    public void Delete(string alias)
    {
        ValidateAlias(alias);
        if (Aliases().Contains(alias, StringComparer.Ordinal)) Manager.RemoveAlias(alias);
    }

    public void Prune(AppSettings settings)
    {
        var keep = new[] { settings.ImmichCredential?.Alias, settings.SmbCredential?.Alias };
        foreach (string alias in Aliases())
            if (CredentialReference.IsOwnedAlias(alias) && !keep.Contains(alias, StringComparer.Ordinal))
                Manager.RemoveAlias(alias);
        foreach (string legacy in new[] { "frametv_app_immich_key_v1", "frametv_app_smb_password_v1" })
            if (Aliases().Contains(legacy, StringComparer.Ordinal)) Manager.RemoveAlias(legacy);
    }

    private static string[] Aliases()
    {
        try
        {
            return DataManager.GetAliases().Select(value => value[(value.LastIndexOf(' ') + 1)..]).ToArray();
        }
        catch (Exception ex) when ((ex is ArgumentException or InvalidOperationException) &&
            ex.Message.Contains("no data", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<string>(); // Observed CU7000 empty-repository response.
        }
    }

    private static void ValidateAlias(string alias)
    {
        if (!CredentialReference.IsOwnedAlias(alias)) throw new ArgumentException("Invalid credential alias");
    }
}
