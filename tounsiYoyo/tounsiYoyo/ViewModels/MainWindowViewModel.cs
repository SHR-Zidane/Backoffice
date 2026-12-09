using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using tounsiYoyo.Model;
using tounsiYoyo.Services;

namespace tounsiYoyo.ViewModels;

public partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly MqttTimeService _mqttTimeService;

    // Dernier état connu d'après l'heure du broker ; null tant qu'aucune heure n'a été reçue.
    private bool? _lastIsOpen;

    private static readonly TimeSpan CoopTimeout = TimeSpan.FromSeconds(10);

    // Vrai une fois la BP enregistrée auprès de la coopérative (register accepté).
    private bool _registeredToCoop;

    // Dernier état annoncé à la coopérative ; une BP nouvellement enregistrée y est fermée.
    private bool? _announcedIsOpen;

    /// <summary>Données de la BP envoyées à la coopérative lors de l'enregistrement.</summary>
    public Business? Business { get; set; }

    public string BusinessId { get; set; } = string.Empty;

    public string BusinessName { get; set; } = string.Empty;

    [ObservableProperty]
    private string formattedDate = "Heure non chargée";

    [ObservableProperty]
    private string shopStatus = string.Empty;

    [ObservableProperty]
    private string connectionStatus = "Non connecté";

    [ObservableProperty]
    private string coopStatus = "Coopérative : non enregistrée";

    [ObservableProperty]
    private bool isConnected;

    public MainWindowViewModel(MqttTimeService mqttTimeService)
    {
        _mqttTimeService = mqttTimeService;
        _mqttTimeService.TimeReceived += OnTimeReceived;
        _mqttTimeService.StatusChanged += OnStatusChanged;
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(BusinessId))
            {
                _mqttTimeService.ClientIdPrefix = BusinessId;
            }

            await _mqttTimeService.ConnectAsync();
            IsConnected = true;
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"Échec MQTT : {ex.Message}";
            IsConnected = false;
            return;
        }

        // Sans clé privée, l'heure reste affichée mais rien ne peut être envoyé (tout message est signé).
        try
        {
            _mqttTimeService.SigningKey?.Dispose();
            _mqttTimeService.SigningKey = null;
            _mqttTimeService.SigningKey = BpKeyStore.LoadPrivateKey(BusinessId);
        }
        catch (Exception ex)
        {
            CoopStatus = $"Coopérative : enregistrement impossible ({ex.Message})";
            return;
        }

        await RegisterToCoopAsync();
    }

    /// <summary>
    /// Construit l'objet « bp » du contrat UMDD : champs en PascalCase, prix en centimes.
    /// La clé publique n'en fait pas partie : elle est dans pubkeys/&lt;Id&gt;.pub.pem du dépôt UMDD.
    /// </summary>
    private static JsonObject BuildCoopBp(Business business)
    {
        return new JsonObject
        {
            ["Id"] = business.ID,
            ["Name"] = business.Name,
            ["Logo"] = business.Logo,
            ["Special"] = new JsonObject
            {
                ["Id"] = business.special.ID,
                ["Name"] = business.special.Name,
                ["Picture"] = business.special.Picture,
                ["Price"] = (int)Math.Round((decimal)business.special.Price * 100m),
            },
        };
    }

    private async Task RegisterToCoopAsync()
    {
        _registeredToCoop = false;
        _announcedIsOpen = null;

        if (Business is null || Business.special is null)
        {
            CoopStatus = "Coopérative : données de la BP non chargées, enregistrement impossible.";
            return;
        }

        try
        {
            JsonObject bp = BuildCoopBp(Business);
            if (!CoopContracts.IsBp(JsonSerializer.SerializeToElement(bp)))
            {
                CoopStatus = "Coopérative : les données de la BP ne respectent pas le contrat bp.";
                return;
            }

            CoopStatus = "Coopérative : enregistrement en cours…";
            MqttTimeService.CoopReply reply = await _mqttTimeService.SendCoopCommandAsync(
                Business.ID, "register", new JsonObject { ["bp"] = bp }, CoopTimeout);
            if (!reply.IsOk)
            {
                CoopStatus = $"Coopérative : enregistrement refusé ({reply.Message})";
                return;
            }

            _registeredToCoop = true;
            _announcedIsOpen = false;
            CoopStatus = "Coopérative : enregistrée (fermée)";

            // Si l'heure officielle est déjà connue, on annonce tout de suite l'état réel.
            if (_lastIsOpen is bool isOpen)
            {
                await AnnounceStatusToCoopAsync(isOpen);
            }
        }
        catch (Exception ex)
        {
            CoopStatus = $"Coopérative : échec de l'enregistrement ({ex.Message})";
        }
    }

    private async Task AnnounceStatusToCoopAsync(bool isOpen)
    {
        if (!_registeredToCoop || _announcedIsOpen == isOpen)
        {
            return;
        }

        // Noté avant l'envoi pour ne pas renvoyer la commande à chaque seconde.
        _announcedIsOpen = isOpen;
        try
        {
            MqttTimeService.CoopReply reply = await _mqttTimeService.SendCoopCommandAsync(
                BusinessId, "setStatus", new JsonObject { ["status"] = isOpen ? "open" : "closed" }, CoopTimeout);
            CoopStatus = reply.IsOk
                ? $"Coopérative : enregistrée ({(isOpen ? "ouverte" : "fermée")})"
                : $"Coopérative : setStatus refusé ({reply.Message})";
        }
        catch (Exception ex)
        {
            CoopStatus = $"Coopérative : échec de setStatus ({ex.Message})";
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        try
        {
            // Une BP déconnectée ne doit pas rester annoncée ouverte.
            await AnnounceStatusToCoopAsync(false);
            _registeredToCoop = false;
            _announcedIsOpen = null;
            _lastIsOpen = null;
            CoopStatus = "Coopérative : non enregistrée";

            await _mqttTimeService.DisconnectAsync();
            ConnectionStatus = "Déconnecté du broker.";
            IsConnected = false;
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"Échec de la déconnexion MQTT : {ex.Message}";
        }
    }

    public void ShowDate(DateTimeOffset dateTime)
    {
        DateTime localDateTime = dateTime.LocalDateTime;
        FormattedDate = localDateTime.ToString("HH:mm:ss dd/MM/yyyy", CultureInfo.InvariantCulture);
        ShopStatus = OpeningHours.IsOpen(localDateTime) ? "Ouvert" : "Fermé";
    }

    private void OnTimeReceived(DateTimeOffset dateTime, bool certified)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ShowDate(dateTime);
            ConnectionStatus = certified
                ? "Heure synchronisée depuis le broker (signature de SERV-time vérifiée)."
                : "Heure synchronisée depuis le broker (origine non certifiée : signature de SERV-time invérifiable).";

            bool isOpen = OpeningHours.IsOpen(dateTime.LocalDateTime);
            bool changed = _lastIsOpen is bool previous && previous != isOpen;
            _lastIsOpen = isOpen;
            if (changed)
            {
                _ = PublishShopStatusLogAsync(isOpen, dateTime);
            }

            _ = AnnounceStatusToCoopAsync(isOpen);
        });
    }

    private async Task PublishShopStatusLogAsync(bool isOpen, DateTimeOffset dateTime)
    {
        string from = string.IsNullOrWhiteSpace(BusinessId) ? "tounsiYoyo" : BusinessId;
        string name = string.IsNullOrWhiteSpace(BusinessName) ? "Le commerce" : BusinessName;
        string text = isOpen ? $"{name} : ouverture du commerce" : $"{name} : fermeture du commerce";

        try
        {
            await _mqttTimeService.PublishLogAsync(from, dateTime, "info", text);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ConnectionStatus = $"Échec de l'envoi du log : {ex.Message}");
        }
    }

    private void OnStatusChanged(string status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ConnectionStatus = status;
            IsConnected = _mqttTimeService.IsConnected;
            if (!IsConnected)
            {
                // Connexion perdue : il faudra se réenregistrer à la prochaine connexion.
                _registeredToCoop = false;
                _announcedIsOpen = null;
                CoopStatus = "Coopérative : non enregistrée";
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        _mqttTimeService.TimeReceived -= OnTimeReceived;
        _mqttTimeService.StatusChanged -= OnStatusChanged;
        await _mqttTimeService.DisposeAsync();
    }
}
