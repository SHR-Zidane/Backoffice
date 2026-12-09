using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using tounsiYoyo.Model;
using tounsiYoyo.Services;
using tounsiYoyo.ViewModels;

namespace tounsiYoyo;

public partial class MainWindow : Window
{
    private const string MqttBrokerHost = "mqtt.blue.section-inf.ch";
    private const int MqttBrokerPort = 1883;
    private const string MqttUsername = "ict";
    private const string MqttPassword = "321";
    private const string MqttTimeTopic = "umddcmid3b/time";
    private const string MqttLogTopic = "umddcmid3b/log";
    private const string MqttCoopTopic = "umddcmid3b/coop";

    private readonly MainWindowViewModel _viewModel;
    private Business? _business;
    private string? _resolvedJsonPath;

    public MainWindow()
    {
        InitializeComponent();
        MqttTimeService mqttTimeService = new(
            Environment.GetEnvironmentVariable("MQTT_BROKER_HOST") ?? MqttBrokerHost,
            GetMqttBrokerPort(),
            Environment.GetEnvironmentVariable("MQTT_TIME_TOPIC") ?? MqttTimeTopic,
            Environment.GetEnvironmentVariable("MQTT_USERNAME") ?? MqttUsername,
            Environment.GetEnvironmentVariable("MQTT_PASSWORD") ?? MqttPassword,
            logTopic: Environment.GetEnvironmentVariable("MQTT_LOG_TOPIC") ?? MqttLogTopic,
            coopTopic: Environment.GetEnvironmentVariable("MQTT_COOP_TOPIC") ?? MqttCoopTopic);
        _viewModel = new MainWindowViewModel(mqttTimeService);
        DataContext = _viewModel;
        _viewModel.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == nameof(MainWindowViewModel.IsConnected))
            {
                UpdateMqttButtons();
            }
            else if (eventArgs.PropertyName == nameof(MainWindowViewModel.ShopStatus))
            {
                UpdateShopPill();
            }
        };
        Closed += async (_, _) => await _viewModel.DisposeAsync();
        LoadData();
    }

    private static int GetMqttBrokerPort()
    {
        string? configuredPort = Environment.GetEnvironmentVariable("MQTT_BROKER_PORT");
        if (configuredPort is null)
        {
            return MqttBrokerPort;
        }

        if (!int.TryParse(configuredPort, out int port) || port is < 1 or > 65535)
        {
            throw new InvalidOperationException("MQTT_BROKER_PORT doit être un port compris entre 1 et 65535.");
        }

        return port;
    }

    /// <summary>Pastille d'état de l'en-tête : ouvert (vert) ou fermé (rouge), en français et en arabe.</summary>
    private void UpdateShopPill()
    {
        string status = _viewModel.ShopStatus;
        if (string.IsNullOrEmpty(status))
        {
            return;
        }

        bool isOpen = status == "Ouvert";
        ShopPillText.Text = status;
        ShopPillArabic.Text = isOpen ? "مفتوح" : "مغلق";
        ShopPill.Background = new SolidColorBrush(Color.Parse(isOpen ? "#2E9E6B" : "#B5483F"));
    }

    private void LoadData()
    {
        try
        {
            string path = JsonPathResolver.ResolvePath();
            _resolvedJsonPath = path;

            if (!File.Exists(path))
            {
                ShowError($"Fichier de données introuvable : '{path}'.");
                return;
            }

            string jsonString = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(jsonString))
            {
                ShowError($"Le fichier '{path}' est vide.");
                return;
            }

            Business? data = JsonSerializer.Deserialize<Business>(jsonString);
            if (data == null)
            {
                ShowError($"Impossible de désérialiser les données depuis '{path}'.");
                return;
            }

            _business = data;
            _viewModel.BusinessId = data.ID;
            _viewModel.BusinessName = data.Name;
            _viewModel.Business = data;

            BusinessName.Text = data.Name;
            BusinessID.Text = $"ID : {data.ID}";
            if (!string.IsNullOrWhiteSpace(data.Logo))
            {
                BusinessLogo.Source = Base64ToBitmap(data.Logo);
            }

            if (data.special != null)
            {
                SpecialName.Text = data.special.Name;
                SpecialID.Text = $"ID : {data.special.ID}";
                SpecialPrice.Value = (decimal)data.special.Price;

                if (!string.IsNullOrWhiteSpace(data.special.Picture))
                {
                    SpecialLogo.Source = Base64ToBitmap(data.special.Picture);
                }
            }
        }
        catch (JsonException jex)
        {
            ShowError($"Format JSON invalide dans le fichier : {jex.Message}");
        }
        catch (Exception ex)
        {
            ShowError($"Erreur lors de la lecture des données : {ex.Message}");
        }
    }

    private static Bitmap Base64ToBitmap(string base64String)
    {
        int comma = base64String.IndexOf(',');
        if (comma >= 0)
        {
            base64String = base64String[(comma + 1)..];
        }

        byte[] imageBytes = Convert.FromBase64String(base64String.Trim());
        using MemoryStream stream = new MemoryStream(imageBytes);
        return new Bitmap(stream);
    }

    private void ReadTime_button_click(object? sender, RoutedEventArgs e)
    {
        try
        {
            _viewModel.ShowDate(ReadTimeFromFile());
        }
        catch (Exception ex)
        {
            ShowError($"Erreur lors de la lecture de l'heure : {ex.Message}");
        }
    }

    private DateTimeOffset ReadTimeFromFile()
    {
        string path = JsonPathResolver.ResolvePath("timestamp.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Fichier d'heure introuvable.", path);
        }

        return Time.LoadFromJson(path).ToDateTimeOffset();
    }

    private async void ConnectMqtt_button_click(object? sender, RoutedEventArgs e)
    {
        MqttConnectButton.IsEnabled = false;
        await _viewModel.ConnectCommand.ExecuteAsync(null);
        UpdateMqttButtons();
    }

    private async void DisconnectMqtt_button_click(object? sender, RoutedEventArgs e)
    {
        await _viewModel.DisconnectCommand.ExecuteAsync(null);
        UpdateMqttButtons();
    }

    private void UpdateMqttButtons()
    {
        MqttConnectButton.IsEnabled = !_viewModel.IsConnected;
        MqttDisconnectButton.IsEnabled = _viewModel.IsConnected;
    }

    public void Export_button_click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Business businessToExport;
            if (_business != null)
            {
                businessToExport = _business;
                if (SpecialPrice.Value.HasValue && businessToExport.special != null)
                {
                    businessToExport.special.Price = (float)SpecialPrice.Value.Value;
                }
            }
            else
            {
                float price = SpecialPrice.Value.HasValue ? (float)SpecialPrice.Value.Value : 19.9f;
                businessToExport = new Business("COM-1510", "Tounsi Yoyo", new Special("PROD-1510", "Yoyo", price));
            }

            string exportPath = _resolvedJsonPath ?? JsonPathResolver.ResolvePath();
            businessToExport.Export(exportPath);

            ShowSuccess($"Business exporté avec succès vers {Path.GetFileName(exportPath)}");
        }
        catch (Exception ex)
        {
            ShowError($"Erreur lors de l'exportation : {ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        ShowStatus(message, "#F8D7DA", "#F5C6CB", "#721C24");
    }

    private void ShowSuccess(string message)
    {
        ShowStatus(message, "#D4EDDA", "#C3E6CB", "#155724");
    }

    private void ShowStatus(string message, string background, string border, string foreground)
    {
        StatusBanner.Background = new SolidColorBrush(Color.Parse(background));
        StatusBanner.BorderBrush = new SolidColorBrush(Color.Parse(border));
        StatusMessage.Foreground = new SolidColorBrush(Color.Parse(foreground));
        StatusMessage.Text = message;
        StatusBanner.IsVisible = true;
    }

}
