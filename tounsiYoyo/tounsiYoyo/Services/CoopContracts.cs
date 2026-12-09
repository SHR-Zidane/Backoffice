using System.Text.Json;
using Json.Schema;

namespace tounsiYoyo.Services;

/// <summary>
/// Validation contre les schémas UMDD embarqués (copies de doc/contracts du dépôt ETML-INF/UMDD).
/// </summary>
public static class CoopContracts
{
    // Sans cette option, "format" (uuid, date-time) n'est pas vérifié.
    private static readonly EvaluationOptions Options = new() { RequireFormatValidation = true };

    // Registre dédié : bp référence "image" et "specialty" par leur $id.
    private static readonly BuildOptions Build = new() { SchemaRegistry = new SchemaRegistry() };

    // Ordre de chargement : les schémas référencés avant ceux qui les référencent.
    private static readonly JsonSchema Image = Load("image.schema.json");
    private static readonly JsonSchema Specialty = Load("specialty.schema.json");
    private static readonly JsonSchema Bp = Load("bp.schema.json");
    private static readonly JsonSchema Envelope = Load("envelope.schema.json");
    private static readonly JsonSchema Command = Load("command.schema.json");
    private static readonly JsonSchema Log = Load("log.schema.json");

    public static bool IsEnvelope(JsonElement element) => Envelope.Evaluate(element, Options).IsValid;

    public static bool IsCommand(JsonElement element) => Command.Evaluate(element, Options).IsValid;

    public static bool IsLog(JsonElement element) => Log.Evaluate(element, Options).IsValid;

    public static bool IsBp(JsonElement element) => Bp.Evaluate(element, Options).IsValid;

    private static JsonSchema Load(string name)
    {
        using Stream stream = typeof(CoopContracts).Assembly
            .GetManifestResourceStream($"tounsiYoyo.Contracts.{name}")
            ?? throw new InvalidOperationException($"Schéma {name} introuvable");
        using JsonDocument document = JsonDocument.Parse(stream);
        // Clone : le schéma garde une référence à l'élément après libération du document.
        return JsonSchema.Build(document.RootElement.Clone(), Build);
    }
}
