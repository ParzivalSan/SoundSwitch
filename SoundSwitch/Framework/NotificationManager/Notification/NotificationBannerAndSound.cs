using System.Collections.Generic;
using System.Drawing;

using SoundSwitch.Audio.Manager.Interop.Enum;
using SoundSwitch.Common.Framework.Audio.Device;
using SoundSwitch.Framework.Audio;
using SoundSwitch.Framework.NotificationManager.Notification.Configuration;
using SoundSwitch.Localization;
using SoundSwitch.Model;

namespace SoundSwitch.Framework.NotificationManager.Notification;

/// <summary>Shows the microphone banner and plays its mute/unmute sound for the same state change.</summary>
internal sealed class NotificationBannerAndSound(INotificationSettings settings, IDeviceService deviceService) : INotification
{
    private readonly NotificationBanner _banner = new(settings, deviceService);
    private readonly NotificationSound _sound = new();

    public NotificationType TypeEnum => NotificationType.BannerAndSoundNotification;
    public string Label => $"{SettingsStrings.notification_option_banner} + {SettingsStrings.notification_option_sound}";
    public INotificationConfiguration Configuration
    {
        get => _banner.Configuration;
        set
        {
            _banner.Configuration = value;
            _sound.Configuration = value;
        }
    }

    public void NotifyDefaultChanged(DeviceFullInfo audioDevice) => _banner.NotifyDefaultChanged(audioDevice);
    public void NotifyProfileChanged(Profile.Profile profile, Bitmap icon, uint? processId) => _banner.NotifyProfileChanged(profile, icon, processId);
    public void NotifyAppRuleMatched(AppSoundRule rule, AppSoundRuleDevicePair pair, string processName, DeviceFullInfo playback, DeviceFullInfo recording, IReadOnlyCollection<EDataFlow> flowsWritten, Bitmap icon, uint processId) =>
        _banner.NotifyAppRuleMatched(rule, pair, processName, playback, recording, flowsWritten, icon, processId);
    public void NotifyAppRuleNoProcess(AppSoundRule rule) => _banner.NotifyAppRuleNoProcess(rule);
    public void NotifyAppRuleNoDevice(AppSoundRule rule) => _banner.NotifyAppRuleNoDevice(rule);
    public void NotifyMicrophoneMuteChanged(string deviceId, string microphoneName, bool newMuteState)
    {
        _banner.NotifyMicrophoneMuteChanged(deviceId, microphoneName, newMuteState);
        _sound.NotifyMicrophoneMuteChanged(deviceId, microphoneName, newMuteState);
    }
    public bool SupportIcon => true;
    public void OnSoundChanged(CachedSound newSound) => _sound.OnSoundChanged(newSound);
    public bool SupportCustomSound() => true;
    public bool IsAvailable() => true;
}
