using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Notifications;

/// <summary>The webhook settings are off by default and survive Save and Load unchanged.</summary>
public sealed class WebhookConfigRoundTripTests
{
    [Fact]
    public void A_default_config_round_trips_with_the_webhook_off_and_every_event_on()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-webhook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            ConfigLoader.Save(new AutopilotConfig(), folder);
            var loaded = ConfigLoader.Load(folder);

            Assert.False(loaded.Notifications.Webhook.Enabled);
            Assert.Null(loaded.Notifications.Webhook.Url);
            Assert.Null(loaded.Notifications.Webhook.SecretEnvVar);
            Assert.Equal(WebhookEvents.All, loaded.Notifications.Webhook.Events);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_configured_webhook_round_trips()
    {
        var config = new AutopilotConfig
        {
            Notifications = new NotificationsConfig { Webhook = new WebhookConfig { Url = "https://hooks.example.com/in", Events = ["failed"], SecretEnvVar = "HOOK_SECRET" } },
        };

        var loaded = ConfigLoader.Parse(ConfigLoader.Serialize(config)).Notifications.Webhook;

        Assert.Equal("https://hooks.example.com/in", loaded.Url);
        Assert.Equal(["failed"], loaded.Events);
        Assert.Equal("HOOK_SECRET", loaded.SecretEnvVar);
    }
}
