using System.Security.Cryptography;

namespace Umdd.Security
{
    /// <summary>Clé privée RSA d'un acteur, dans un fichier PEM (PKCS#8).</summary>
    public static class KeyFile
    {
        /// <summary>
        /// Lit la clé privée du fichier. S'il n'existe pas, génère une paire RSA 2048 bits et l'y écrit
        /// (<paramref name="created"/> vaut alors true) : pratique en développement, mais une clé régénérée
        /// devra remplacer celle du dossier pubkeys du dépôt.
        /// </summary>
        public static RSA LoadOrCreate(string path, out bool created)
        {
            var key = RSA.Create();
            if (File.Exists(path))
            {
                key.ImportFromPem(File.ReadAllText(path));
                created = false;
                return key;
            }

            key.KeySize = 2048;
            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (directory is not null) Directory.CreateDirectory(directory);
            File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            created = true;
            return key;
        }
    }
}
