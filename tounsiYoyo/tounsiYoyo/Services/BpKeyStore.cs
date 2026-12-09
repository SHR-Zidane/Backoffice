using System.Security.Cryptography;
using Umdd.Security;

namespace tounsiYoyo.Services;

/// <summary>
/// Clés de signature de la BP (enveloppe v2, RSA).
/// La clé privée reste dans le dossier de données de l'utilisateur (hors du dépôt git) ; la clé publique
/// correspondante est publiée dans le dossier pubkeys du dépôt UMDD (COM-xxxx.pub.pem).
/// </summary>
public static class BpKeyStore
{
    private const string PubkeysFolderName = "pubkeys";

    /// <summary>Chemin de la clé privée RSA (PEM, PKCS#8) ; modifiable avec BP_PRIVATE_KEY_PATH.</summary>
    public static string GetPrivateKeyPath(string bpId)
    {
        return Environment.GetEnvironmentVariable("BP_PRIVATE_KEY_PATH")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "tounsiYoyo",
                $"{bpId}.private.pem");
    }

    /// <summary>Lit la clé privée RSA de la BP, utilisée pour signer tout ce qu'elle envoie.</summary>
    public static RSA LoadPrivateKey(string bpId)
    {
        string path = GetPrivateKeyPath(bpId);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"clé privée introuvable : {path} (à générer avec « openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 »)",
                path);
        }

        RSA key = RSA.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(path));
            return key;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new FormatException($"clé privée illisible : {path} (clé RSA au format PEM attendue)", ex);
        }
    }

    /// <summary>
    /// Clés publiques des acteurs (copie du dossier pubkeys du dépôt UMDD) : dossier de PUBKEYS_DIR,
    /// sinon le premier dossier pubkeys trouvé en remontant depuis le dossier courant ou celui de l'application.
    /// </summary>
    public static PublicKeys LocatePublicKeys()
    {
        string? configured = Environment.GetEnvironmentVariable(PublicKeys.DirectoryVariable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return new PublicKeys(configured.Trim());
        }

        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, PubkeysFolderName);
                if (Directory.Exists(candidate))
                {
                    return new PublicKeys(candidate);
                }
            }
        }

        return new PublicKeys(PubkeysFolderName);
    }
}
