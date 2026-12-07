namespace PgDocker.Core.Interfaces;

public interface IAlertService
{
    /// <summary>Sends to every configured channel; never throws.</summary>
    Task SendFailureAsync(string configPath, string subject, string details);
}
