namespace PgDocker.Services;

using System.Net.Http.Json;
using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using Serilog;

public class AlertService : IAlertService
{
    private readonly IConfigurationService _configService;
    private readonly ILogger _logger;
    private readonly HttpClient _http;

    public AlertService(IConfigurationService configService, ILogger logger, HttpClient? http = null)
    {
        _configService = configService;
        _logger = logger;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task SendFailureAsync(string configPath, string subject, string details)
    {
        AlertsConfig alerts;
        try
        {
            alerts = (await _configService.LoadSharedConfigurationAsync(configPath)).Alerts;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not read alert settings");
            return;
        }

        var text = $"pgdocker on {Environment.MachineName}: {subject}\n{details}".Trim();

        // An alert that fails to send must never hide the original failure: log and move on.
        if (!string.IsNullOrWhiteSpace(alerts.Webhook))
            await TrySendAsync("webhook", () => _http.PostAsJsonAsync(alerts.Webhook, new { text, content = text }));

        if (!string.IsNullOrWhiteSpace(alerts.Telegram.BotToken) && !string.IsNullOrWhiteSpace(alerts.Telegram.ChatId))
            await TrySendAsync("Telegram", () => _http.PostAsJsonAsync(
                $"https://api.telegram.org/bot{alerts.Telegram.BotToken}/sendMessage",
                new { chat_id = alerts.Telegram.ChatId, text }));
    }

    private async Task TrySendAsync(string channel, Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            using var response = await send();
            if (!response.IsSuccessStatusCode)
                _logger.Warning("Alert via {Channel} was rejected: HTTP {Status}", channel, (int)response.StatusCode);
            else
                _logger.Information("Alert sent via {Channel}", channel);
        }
        catch (Exception ex)
        {
            _logger.Warning("Alert via {Channel} could not be sent: {Error}", channel, ex.Message);
        }
    }
}
