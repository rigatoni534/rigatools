using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Rigatools.Desktop;

/// <summary>Windows app notifications through the Windows App SDK.</summary>
public sealed class NotificationService
{
    private readonly ILogger _log;
    private bool _registered;

    public NotificationService(ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger("Rigatools.Notifications");

        try
        {
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log.LogWarning(ex, "Could not register for Windows notifications");
        }
    }

    public string? LastError { get; private set; }

    public void Show(string title, string message)
    {
        if (!_registered)
        {
            return;
        }

        try
        {
            var notification = new AppNotificationBuilder()
                .AddText(title)
                .AddText(message)
                .BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log.LogWarning(ex, "Could not show the notification {Title}", title);
        }
    }
}
