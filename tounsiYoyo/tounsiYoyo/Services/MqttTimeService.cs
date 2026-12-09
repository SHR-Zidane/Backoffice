using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Json.Schema;
using MQTTnet;
using MQTTnet.Protocol;
using Umdd.Security;

namespace tounsiYoyo.Services;

public sealed class MqttTimeService : IAsyncDisposable
{
    private readonly string _brokerHost;
    private readonly int _brokerPort;
    private readonly string _topic;
    private readonly string? _username;
    private readonly string? _password;
    private readonly string _logTopic;
    private readonly string _coopTopic;
    private readonly JsonSchema _schema;
    private IMqttClient? _client;

    // Requêtes envoyées à la coopérative en attente de réponse, indexées par l'id de leur enveloppe.
    private readonly ConcurrentDictionary<string, PendingCoopRequest> _pendingCoopRequests = new();

    private sealed record PendingCoopRequest(string From, string Command, TaskCompletionSource<CoopReply> Completion)
    {
        /// <summary>Vrai si une réponse à cette requête a été écartée faute de signature vérifiable.</summary>
        public bool UnverifiedReplySeen { get; set; }
    }

    /// <summary>Réponse de SERV-Coop à une commande.</summary>
    public sealed record CoopReply(bool IsOk, string? Message, JsonElement? Args = null);

    public const string CoopNodeName = PublicKeys.CoopName;

    public const string TimeNodeName = "SERV-time";

    /// <summary>Clé privée RSA de la BP : signe toutes les enveloppes émises (v2).</summary>
    public RSA? SigningKey { get; set; }

    /// <summary>Clés publiques des acteurs (dossier pubkeys) : vérifient les enveloppes reçues.</summary>
    public PublicKeys PublicKeys { get; set; } = BpKeyStore.LocatePublicKeys();

    /// <summary>Préfixe du client id MQTT (l'Id de la BP) ; un guid est ajouté pour le rendre unique.</summary>
    public string ClientIdPrefix { get; set; } = "tounsiYoyo";

    // Laisse les accents tels quels dans le JSON au lieu de les échapper en \uXXXX.
    private static readonly JsonSerializerOptions LogJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>Heure reçue du broker ; le booléen indique si la signature de SERV-time a pu être vérifiée.</summary>
    public event Action<DateTimeOffset, bool>? TimeReceived;
    public event Action<string>? StatusChanged;

    public bool IsConnected => _client?.IsConnected == true;

    public MqttTimeService(
        string brokerHost,
        int brokerPort,
        string topic,
        string? username = null,
        string? password = null,
        string? schemaPath = null,
        string logTopic = "umddcmid3b/log",
        string coopTopic = "umddcmid3b/coop")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(coopTopic);
        _coopTopic = coopTopic.Trim();
        ArgumentException.ThrowIfNullOrWhiteSpace(logTopic);
        _logTopic = logTopic.Trim();
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentOutOfRangeException.ThrowIfLessThan(brokerPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(brokerPort, 65535);

        _brokerHost = brokerHost.Trim();
        _brokerPort = brokerPort;
        _topic = topic.Trim();
        _username = username;
        _password = password;

        string resolvedSchemaPath = schemaPath ?? Path.Combine(AppContext.BaseDirectory, "time.schema.json");
        _schema = JsonSchema.FromText(File.ReadAllText(resolvedSchemaPath));
    }

    public async Task ConnectAsync()
    {
        if (IsConnected)
        {
            return;
        }

        IMqttClient client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += HandleMqttMessageAsync;
        client.DisconnectedAsync += eventArgs =>
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
                client.Dispose();
                StatusChanged?.Invoke("Connexion MQTT interrompue.");
            }

            return Task.CompletedTask;
        };
        _client = client;

        try
        {
            MqttClientOptionsBuilder optionsBuilder = new MqttClientOptionsBuilder()
                .WithTcpServer(_brokerHost, _brokerPort)
                .WithClientId($"{ClientIdPrefix}-{Guid.NewGuid():N}");
            if (!string.IsNullOrWhiteSpace(_username))
            {
                optionsBuilder.WithCredentials(_username, _password);
            }

            await client.ConnectAsync(optionsBuilder.Build());
            await client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic(_topic).Build());
            await client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic(_coopTopic).Build());
            StatusChanged?.Invoke($"Connecté et abonné à « {_topic} ».");
        }
        catch
        {
            _client = null;
            client.Dispose();
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        IMqttClient? client = _client;
        _client = null;
        if (client is null)
        {
            return;
        }

        try
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync();
            }
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>
    /// Construit un message de log au format attendu par SERV-Log : enveloppe v2 signée par la BP.
    /// </summary>
    public static string BuildLogMessage(string from, DateTimeOffset timestamp, string level, string text, RSA signingKey)
    {
        JsonObject payload = new() { ["level"] = level, ["text"] = text };
        return Envelopes.Signed(from, "*", "log", payload, signingKey, timestamp).ToJsonString(LogJsonOptions);
    }

    private RSA RequireSigningKey()
    {
        return SigningKey
            ?? throw new InvalidOperationException("Clé privée de la BP non chargée : impossible de signer le message.");
    }

    public async Task PublishLogAsync(string from, DateTimeOffset timestamp, string level, string text)
    {
        IMqttClient? client = _client;
        if (client is null || !client.IsConnected)
        {
            throw new InvalidOperationException("Client MQTT non connecté.");
        }

        string json = BuildLogMessage(from, timestamp, level, text, RequireSigningKey());

        // Tout message émis doit respecter les schémas.
        using (JsonDocument document = JsonDocument.Parse(json))
        {
            if (!CoopContracts.IsEnvelope(document.RootElement)
                || !CoopContracts.IsLog(document.RootElement.GetProperty("payload")))
            {
                throw new InvalidOperationException("Le log ne respecte pas les schémas envelope/log.");
            }
        }

        MqttApplicationMessage message = new MqttApplicationMessageBuilder()
            .WithTopic(_logTopic)
            .WithPayload(json)
            .Build();
        await client.PublishAsync(message);
    }

    /// <summary>
    /// Construit une commande pour SERV-Coop : enveloppe v2 de type « command », statut « pending »,
    /// signée par la BP. L'id de l'enveloppe (généré) sert à relier la réponse à la requête.
    /// </summary>
    public static JsonObject BuildCoopCommand(string from, DateTimeOffset timestamp, string command, JsonObject args, RSA signingKey)
    {
        JsonObject payload = new()
        {
            ["command"] = command,
            ["status"] = "pending",
            ["args"] = args,
        };
        return Envelopes.Signed(from, CoopNodeName, "command", payload, signingKey, timestamp);
    }

    /// <summary>
    /// Envoie une commande à SERV-Coop et attend sa réponse (reliée par le champ « ref »).
    /// </summary>
    public async Task<CoopReply> SendCoopCommandAsync(string from, string command, JsonObject args, TimeSpan timeout)
    {
        IMqttClient? client = _client;
        if (client is null || !client.IsConnected)
        {
            throw new InvalidOperationException("Client MQTT non connecté.");
        }

        JsonObject signed = BuildCoopCommand(from, DateTimeOffset.UtcNow, command, args, RequireSigningKey());
        string id = signed["id"]!.GetValue<string>();
        string json = signed.ToJsonString(LogJsonOptions);

        // Tout message émis doit respecter les schémas.
        using (JsonDocument document = JsonDocument.Parse(json))
        {
            if (!CoopContracts.IsEnvelope(document.RootElement)
                || !CoopContracts.IsCommand(document.RootElement.GetProperty("payload")))
            {
                throw new InvalidOperationException($"La commande « {command} » ne respecte pas les schémas envelope/command.");
            }
        }

        TaskCompletionSource<CoopReply> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingCoopRequest pending = new(from, command, completion);
        _pendingCoopRequests[id] = pending;
        try
        {
            MqttApplicationMessage message = new MqttApplicationMessageBuilder()
                .WithTopic(_coopTopic)
                .WithPayload(json)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();
            await client.PublishAsync(message);
            return await completion.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(pending.UnverifiedReplySeen
                ? $"Réponse de la coopérative à « {command} » écartée : signature invérifiable (dossier pubkeys à jour ?)."
                : $"Pas de réponse de la coopérative à « {command} ».");
        }
        finally
        {
            _pendingCoopRequests.TryRemove(id, out _);
        }
    }

    private void HandleCoopMessage(string payload)
    {
        // Le topic transporte aussi nos propres requêtes et les échanges des autres BP.
        if (_pendingCoopRequests.IsEmpty)
        {
            return;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement envelope = document.RootElement;
            if (!CoopContracts.IsEnvelope(envelope) || envelope.GetProperty("type").GetString() != "command")
            {
                return;
            }

            JsonElement command = envelope.GetProperty("payload");
            if (!CoopContracts.IsCommand(command)
                || !command.TryGetProperty("ref", out JsonElement reference)
                || !_pendingCoopRequests.TryGetValue(reference.GetString()!, out PendingCoopRequest? pending))
            {
                return;
            }

            // On ne traite que la réponse de la coopérative adressée à notre BP pour cette requête.
            string status = command.GetProperty("status").GetString()!;
            if (status == "pending"
                || !string.Equals(envelope.GetProperty("to").GetString(), pending.From, StringComparison.Ordinal)
                || !string.Equals(envelope.GetProperty("from").GetString(), CoopNodeName, StringComparison.OrdinalIgnoreCase)
                || command.GetProperty("command").GetString() != pending.Command + "Reply")
            {
                return;
            }

            // Un message dont la signature ne peut pas être vérifiée n'est pas traité.
            if (!PublicKeys.Verify(envelope))
            {
                pending.UnverifiedReplySeen = true;
                return;
            }

            string? message = command.TryGetProperty("message", out JsonElement m) ? m.GetString() : null;
            // Clone : args doit survivre à la libération du document.
            JsonElement? replyArgs = command.TryGetProperty("args", out JsonElement a) ? a.Clone() : null;
            pending.Completion.TrySetResult(new CoopReply(status == "ok", message, replyArgs));
        }
        catch (JsonException)
        {
            // Message illisible : ignoré.
        }
    }

    private Task HandleMqttMessageAsync(MqttApplicationMessageReceivedEventArgs eventArgs)
    {
        string payload = Encoding.UTF8.GetString(eventArgs.ApplicationMessage.Payload.ToArray());
        if (eventArgs.ApplicationMessage.Topic == _coopTopic)
        {
            HandleCoopMessage(payload);
            return Task.CompletedTask;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement json = document.RootElement;
            if (!_schema.Evaluate(json).IsValid)
            {
                StatusChanged?.Invoke("Message invalide : le message ne respecte pas time.schema.json.");
                return Task.CompletedTask;
            }

            // SERV-Time publie chaque seconde une enveloppe v1 (non signée) et une v2 (signée) :
            // seule la v2 émise par SERV-time est traitée.
            if (!json.TryGetProperty("v", out JsonElement version)
                || !version.TryGetInt32(out int v) || v != Envelopes.Version
                || !json.TryGetProperty("from", out JsonElement sender)
                || !string.Equals(sender.GetString(), TimeNodeName, StringComparison.OrdinalIgnoreCase))
            {
                return Task.CompletedTask;
            }

            // Transition : une heure dont la signature n'est pas vérifiable avec pubkeys/SERV-time.pub.pem
            // reste utilisée (comme l'était la v1), mais elle est signalée comme non certifiée.
            bool certified = PublicKeys.Verify(json);

            long unixTimestamp = json.GetProperty("payload").GetProperty("timestamp").GetInt64();
            DateTimeOffset dateTime = DateTimeOffset.FromUnixTimeSeconds(unixTimestamp);
            TimeReceived?.Invoke(dateTime, certified);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        {
            StatusChanged?.Invoke($"Message horaire invalide : {ex.Message}");
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
    }
}
