using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Json.Schema;
using MQTTnet;
using MQTTnet.Protocol;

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

    private sealed record PendingCoopRequest(string From, string Command, TaskCompletionSource<CoopReply> Completion);

    /// <summary>Réponse de SERV-Coop à une commande.</summary>
    public sealed record CoopReply(bool IsOk, string? Message);

    public const string CoopNodeName = "SERV-coop";

    /// <summary>Préfixe du client id MQTT (l'Id de la BP) ; un guid est ajouté pour le rendre unique.</summary>
    public string ClientIdPrefix { get; set; } = "tounsiYoyo";

    // Laisse les accents tels quels dans le JSON au lieu de les échapper en \uXXXX.
    private static readonly JsonSerializerOptions LogJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    public event Action<DateTimeOffset>? TimeReceived;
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
    /// Construit un message de log au format attendu par SERV-Log
    /// (même enveloppe que les messages du service de temps).
    /// </summary>
    public static string BuildLogMessage(string from, DateTimeOffset timestamp, string level, string text)
    {
        return JsonSerializer.Serialize(new
        {
            v = 1,
            id = Guid.NewGuid().ToString(),
            from,
            to = "*",
            ts = timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            type = "log",
            payload = new { level, text },
        }, LogJsonOptions);
    }

    public async Task PublishLogAsync(string from, DateTimeOffset timestamp, string level, string text)
    {
        IMqttClient? client = _client;
        if (client is null || !client.IsConnected)
        {
            throw new InvalidOperationException("Client MQTT non connecté.");
        }

        MqttApplicationMessage message = new MqttApplicationMessageBuilder()
            .WithTopic(_logTopic)
            .WithPayload(BuildLogMessage(from, timestamp, level, text))
            .Build();
        await client.PublishAsync(message);
    }

    /// <summary>
    /// Construit une commande pour SERV-Coop (enveloppe de type « command », statut « pending »).
    /// </summary>
    public static string BuildCoopCommand(string id, string from, DateTimeOffset timestamp, string command, JsonObject args)
    {
        JsonObject envelope = new()
        {
            ["v"] = 1,
            ["id"] = id,
            ["from"] = from,
            ["to"] = CoopNodeName,
            ["ts"] = timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["type"] = "command",
            ["payload"] = new JsonObject
            {
                ["command"] = command,
                ["status"] = "pending",
                ["args"] = args,
            },
        };
        return envelope.ToJsonString(LogJsonOptions);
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

        string id = Guid.NewGuid().ToString();
        string json = BuildCoopCommand(id, from, DateTimeOffset.UtcNow, command, args);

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
        _pendingCoopRequests[id] = new PendingCoopRequest(from, command, completion);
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
            throw new TimeoutException($"Pas de réponse de la coopérative à « {command} ».");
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

            string? message = command.TryGetProperty("message", out JsonElement m) ? m.GetString() : null;
            pending.Completion.TrySetResult(new CoopReply(status == "ok", message));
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

            long unixTimestamp = json.GetProperty("payload").GetProperty("timestamp").GetInt64();
            DateTimeOffset dateTime = DateTimeOffset.FromUnixTimeSeconds(unixTimestamp);
            TimeReceived?.Invoke(dateTime);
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
