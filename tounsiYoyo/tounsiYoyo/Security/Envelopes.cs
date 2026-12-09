using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Umdd.Security
{
    /// <summary>Construction des enveloppes v2, signées par leur émetteur.</summary>
    public static class Envelopes
    {
        public const int Version = 2;

        /// <summary>Format de ts : UTC, ISO 8601, à la seconde.</summary>
        public static string Timestamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

        /// <summary>Nouvelle enveloppe v2 (id et ts générés), signée avec la clé privée de l'émetteur.</summary>
        public static JsonObject Signed(string from, string to, string type, JsonNode payload, RSA privateKey, DateTimeOffset? at = null)
        {
            var envelope = new JsonObject
            {
                ["v"] = Version,
                ["id"] = Guid.NewGuid().ToString(),
                ["from"] = from,
                ["to"] = to,
                ["ts"] = Timestamp(at ?? DateTimeOffset.UtcNow),
                ["type"] = type,
                ["payload"] = payload
            };
            return EnvelopeSigner.Sign(envelope, privateKey);
        }
    }
}
