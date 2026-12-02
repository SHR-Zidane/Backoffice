using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace tounsiYoyo.Services;

/// <summary>
/// Clé publique ed25519 de la BP. La paire est générée avec ssh-keygen et conservée dans le
/// dossier de données de l'utilisateur (hors du dépôt git) ; seule la clé publique est lue ici.
/// </summary>
public static class BpKeyStore
{
    private const string KeyType = "ssh-ed25519";

    // En-tête DER d'un SubjectPublicKeyInfo ed25519 (OID 1.3.101.112), suivi des 32 octets de la clé.
    private static readonly byte[] Ed25519SpkiPrefix =
        [0x30, 0x2A, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x70, 0x03, 0x21, 0x00];

    /// <summary>Chemin du fichier de clé publique au format OpenSSH (« ssh-ed25519 AAAA… commentaire »).</summary>
    public static string GetPublicKeyPath(string bpId)
    {
        return Environment.GetEnvironmentVariable("BP_PUBLIC_KEY_PATH")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "tounsiYoyo",
                $"{bpId}_ed25519.pub");
    }

    /// <summary>
    /// Retourne la clé publique de la BP au format PEM (SubjectPublicKeyInfo) attendu par le contrat bp.
    /// </summary>
    public static string GetPublicKeyPem(string bpId)
    {
        string path = GetPublicKeyPath(bpId);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"clé publique introuvable : {path}", path);
        }

        return OpenSshToPem(File.ReadAllText(path));
    }

    /// <summary>Convertit une clé publique OpenSSH ed25519 en PEM « BEGIN PUBLIC KEY ».</summary>
    public static string OpenSshToPem(string openSshPublicKey)
    {
        string[] parts = openSshPublicKey.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != KeyType)
        {
            throw new FormatException($"clé publique invalide : le format attendu est « {KeyType} AAAA… ».");
        }

        // Contenu : [longueur][« ssh-ed25519 »][longueur = 32][clé], longueurs sur 4 octets gros-boutistes.
        ReadOnlySpan<byte> blob = Convert.FromBase64String(parts[1]);
        ReadOnlySpan<byte> type = ReadField(ref blob);
        ReadOnlySpan<byte> key = ReadField(ref blob);
        if (!type.SequenceEqual(Encoding.ASCII.GetBytes(KeyType)) || key.Length != 32 || !blob.IsEmpty)
        {
            throw new FormatException("clé publique invalide : ce n'est pas une clé ed25519.");
        }

        return PemEncoding.WriteString("PUBLIC KEY", [.. Ed25519SpkiPrefix, .. key]);
    }

    private static ReadOnlySpan<byte> ReadField(ref ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
        {
            throw new FormatException("clé publique invalide : données tronquées.");
        }

        int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data);
        if (length < 0 || length > data.Length - 4)
        {
            throw new FormatException("clé publique invalide : données tronquées.");
        }

        ReadOnlySpan<byte> field = data.Slice(4, length);
        data = data[(4 + length)..];
        return field;
    }
}
