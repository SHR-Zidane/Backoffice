using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Umdd.Security
{
    /// <summary>
    /// Clés publiques des acteurs, une par fichier PEM (SubjectPublicKeyInfo) dans le dossier pubkeys du dépôt,
    /// nommé d'après l'Id de l'acteur (le from de ses enveloppes) : COM-0112.pub.pem pour une BP, SERV-coop.pub.pem pour un
    /// service. Ajouter un acteur = ajouter son fichier au dépôt.
    ///
    /// Le dossier est relu à chaque recherche : une clé ajoutée est prise en compte sans redémarrage.
    /// Le nom de fichier est comparé sans tenir compte de la casse (SERV-Coop.pub.pem convient pour SERV-coop).
    /// </summary>
    public sealed partial class PublicKeys
    {
        public const string CoopName = "SERV-coop";

        /// <summary>Variable d'environnement qui donne le dossier des clés.</summary>
        public const string DirectoryVariable = "PUBKEYS_DIR";

        private const string FolderName = "pubkeys";

        /// <summary>Extension des fichiers de clé publique : COM-0112.pub.pem.</summary>
        public const string Extension = ".pub.pem";

        public PublicKeys(string folder) => Folder = Path.GetFullPath(folder);

        /// <summary>
        /// Dossier de <c>$PUBKEYS_DIR</c> ; sinon le premier dossier pubkeys trouvé en remontant depuis le dossier
        /// courant (dotnet run depuis le dossier d'un projet trouve celui du dépôt) ; sinon ./pubkeys.
        /// </summary>
        public static PublicKeys FromEnvironment()
        {
            string? configured = Environment.GetEnvironmentVariable(DirectoryVariable);
            if (!string.IsNullOrWhiteSpace(configured)) return new PublicKeys(configured.Trim());

            for (DirectoryInfo? dir = new(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, FolderName);
                if (Directory.Exists(candidate)) return new PublicKeys(candidate);
            }
            return new PublicKeys(FolderName);
        }

        /// <summary>Chemin absolu du dossier des clés.</summary>
        public string Folder { get; }

        public bool Exists => Directory.Exists(Folder);

        /// <summary>Id des acteurs qui ont une clé (noms des fichiers .pub.pem), triés.</summary>
        public IReadOnlyList<string> Ids() =>
            KeyFiles().Select(IdOf).Order(StringComparer.Ordinal).ToList();

        /// <summary>Fichier de la clé de cet acteur, null s'il n'y en a pas (ou si l'Id ne peut pas être un nom de fichier).</summary>
        public string? FileOf(string id)
        {
            if (!ValidId().IsMatch(id) || !Exists) return null;
            string exact = Path.Combine(Folder, id + Extension);
            if (File.Exists(exact)) return exact;
            return KeyFiles().FirstOrDefault(f => IdOf(f).Equals(id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Clé publique (PEM) de cet acteur, null s'il n'en a pas.</summary>
        public string? KeyOf(string id)
        {
            if (FileOf(id) is not { } file) return null;
            try { return File.ReadAllText(file); }
            catch (IOException) { return null; }
        }

        /// <summary>Vrai si l'enveloppe est signée par son émetteur (from), avec la clé de son fichier.</summary>
        public bool Verify(JsonElement envelope)
        {
            if (envelope.ValueKind != JsonValueKind.Object
                || !envelope.TryGetProperty("from", out JsonElement from) || from.ValueKind != JsonValueKind.String)
                return false;
            string? key = KeyOf(from.GetString()!);
            return key is not null && EnvelopeSigner.Verify(envelope, key);
        }

        /// <summary>
        /// Null si pubkeys/{id}.pub.pem est la clé publique de cette clé privée, sinon le problème (à journaliser au
        /// démarrage : sans ce fichier, personne ne peut vérifier les messages de cet acteur).
        /// </summary>
        public string? CheckOwnKey(string id, RSA privateKey)
        {
            string? pem = KeyOf(id);
            if (pem is null)
                return $"{id}.pub.pem absent de {Folder} : ajoutez-y la clé publique de {id} (dépôt, dossier pubkeys)";
            using RSA? key = EnvelopeSigner.ImportPublicKey(pem);
            if (key is null)
                return $"{FileOf(id)} illisible : clé publique RSA au format PEM attendue";
            if (!key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(privateKey.ExportSubjectPublicKeyInfo()))
                return $"{FileOf(id)} ne correspond pas à la clé privée de {id} : ses messages seront refusés";
            return null;
        }

        // Fichiers *.pub.pem du dossier (vide s'il n'existe pas). Le filtre de EnumerateFiles est revérifié :
        // sous Windows, il peut aussi retenir des noms dont l'extension ne fait que commencer pareil.
        private IEnumerable<string> KeyFiles() =>
            Exists
                ? Directory.EnumerateFiles(Folder, "*" + Extension)
                    .Where(f => f.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                : [];

        private static string IdOf(string file)
        {
            string name = Path.GetFileName(file);
            return name[..^Extension.Length];
        }

        // Lettres, chiffres, tiret et souligné : pas de séparateur de chemin ni de "..".
        [GeneratedRegex("^[A-Za-z0-9_-]+$")]
        private static partial Regex ValidId();
    }
}
