# Microphone application sync and independent sounds

**Status:** Proposed
**Author:** ChatGPT (GPT-6) with repository owner
**Branch:** `feature/microphone-sync-sounds`
**Base:** `dev`

---

## 1. Problem

SoundSwitch already toggles the selected/default recording endpoint in `SoundSwitch/Framework/Audio/Microphone/MicrophoneMuteToggler.cs` and publishes microphone mute transitions from `SoundSwitch/Model/DeviceService.cs`. The current notification pipeline routes those transitions to one `NotificationSound` instance, whose single `CustomSound` setting is shared by microphone mute and unmute. The user wants independent WAV files for mute and unmute.

The user also wants the Windows microphone mute hotkey (`Ctrl+Alt+M` by default) to synchronize Discord and Microsoft Teams' in-app mute state, but only while participating in an active call or meeting. A process merely being open is not sufficient evidence of an active call. The integration must not toggle an app that is not in a call, must avoid feedback loops, and must not accidentally unmute an app that is already muted.

## 2. Goals

1. Allow separate optional WAV files for microphone mute and unmute, with independent preview/playback and reset-to-default behaviour.
2. Keep the existing Windows endpoint mute action as the source of truth for the hotkey transition.
3. Synchronize Discord and Teams only when a reliable active-call/meeting state is available.
4. Make app integration independently configurable per application and fail safely when an app is unavailable or its state cannot be determined.
5. Preserve existing configuration compatibility and add automated tests for state transitions and settings.

## 3. Non-goals

- Do not change SoundSwitch's existing global microphone hotkey or endpoint targeting semantics.
- Do not control call participants other than the local user.
- Do not add a cloud service, account sign-in, or privileged driver.
- Do not assume a running Discord/Teams process means an active call.
- Do not use blind toggle injection as a state synchronization mechanism.

## 4. UX

Add a microphone-specific sound section to the Notifications settings. It contains separate Mute and Unmute WAV selectors, preview buttons, and reset actions. Existing generic notification sound settings remain unchanged.

Add an application synchronization section with independent Discord and Microsoft Teams enable toggles. Each integration applies only during an active call/meeting and reports unavailable/unknown state without changing the app.

## 5. Investigation

Verified in the current `dev` source:

- `MicrophoneMuteToggler` writes the Windows capture endpoint mute state.
- `DeviceService.HandleMicrophoneMuteChanged` receives actual endpoint mute transitions and raises `MuteNotificationPending`.
- `NotificationManager` wires microphone mute notifications to the existing notification pipeline.
- `NotificationSound.NotifyMicrophoneMuteChanged` currently selects one `Configuration.CustomSound` for both mute and unmute; the built-in default is used otherwise.
- `SoundSwitchConfiguration` persists a single `CustomNotificationFilePath`; `NotificationSettingsService` exposes one cached custom sound.
- Existing `PlaySoundJob` and `CachedSound` can play decoded audio and should be reused rather than introducing another playback stack.

The current repository inspection does not establish a reliable public API for reading or setting the local user's mute state in both desktop clients, nor a reliable cross-client active-call signal. A process-presence check and sending a blind toggle shortcut are insufficient. The implementation must first validate a state-aware integration strategy for each client. If a client cannot expose a reliable active-call and self-mute state, that client must remain disabled/unsupported rather than risk toggling the wrong state.

## 6. Design

### 6.1 Independent microphone sounds

Add separate persisted paths for microphone-muted and microphone-unmuted WAV files. Keep the existing general notification sound setting for device/profile notifications. Decode the selected sound through the existing `CachedSound` path and play it through `PlaySoundJob`. A missing or invalid custom file falls back to the existing built-in notification sound. Settings changes must invalidate/reload the relevant cached sound.

### 6.2 Application synchronization

Introduce a small application-specific integration boundary with explicit operations to query:
- whether the local user is currently in an active call/meeting;
- the app's current self-mute state;
- the operation to set (not toggle) the app's self-mute state, if supported.

On a Windows microphone mute transition, calculate the desired state from the endpoint event and synchronize only clients whose active-call state is positively confirmed. Query the current client mute state first; do nothing if it already matches. Unknown, unavailable, timed-out, or unsupported states are no-ops with diagnostic logging. Do not send keypresses unless the app-specific mechanism can prove both active-call and current self-mute state, or has an explicit set-state API.

Avoid feedback loops by treating app-originated events as observations, not as new Windows toggle commands. Only the SoundSwitch-originated endpoint transition initiates a synchronization request; subsequent app state observations must not toggle the endpoint.

### 6.3 Migration

No destructive migration. Existing `CustomNotificationFilePath` remains the general notification sound path. New microphone-specific paths default to null, which preserves the built-in microphone notification sound until the user selects custom files.

## 7. Telemetry

No new telemetry events in the initial implementation. Log integration availability and failures locally without logging call content, account identifiers, or participant information.

## 8. Localization

All new user-visible settings, labels, tooltips, preview/reset actions, and unsupported-state explanations must be added to `SettingsStrings.resx` and translated according to the repository's localization workflow.

## 9. Files touched

| File | Change |
|---|---|
| `SoundSwitch/Framework/Configuration/SoundSwitchConfiguration.cs` | Persist separate microphone mute/unmute sound paths and integration preferences. |
| `SoundSwitch/Model/NotificationSettingsService.cs` and `INotificationSettings.cs` | Expose cached sound settings and change notifications. |
| `SoundSwitch/Framework/NotificationManager/Notification/NotificationSound.cs` | Select the correct sound based on mute state. |
| `SoundSwitch/Framework/NotificationManager/NotificationManager.cs` | Pass microphone-specific sound configuration. |
| `SoundSwitch/UI/Forms/Settings.cs` and `Settings.Designer.cs` | Add settings UI. |
| `SoundSwitch/Localization/SettingsStrings.resx` | Add localized strings. |
| `SoundSwitch.Tests/**` | Add persistence, notification selection, and integration transition tests. |
| `website/src/configuration/notifications.md` | Document independent microphone sounds and integration settings. |
| `docs/design/microphone-sync-sounds/2026-12-31-microphone-sync-sounds.md` | Record this decision. |

The app integration implementation files are intentionally not fixed until the Discord and Teams state-detection mechanisms are validated.

## 10. Test plan

### Automated

- Verify legacy configurations with no new sound paths load unchanged.
- Verify mute selects the mute WAV and unmute selects the unmute WAV.
- Verify missing/invalid custom WAV falls back to the built-in sound.
- Verify synchronization is skipped when the client is not in an active call, unavailable, or reports unknown state.
- Verify already-matching app mute state is not toggled.
- Verify app observations do not feed back into Windows endpoint toggles.

### Manual

1. Build on Windows with `dotnet build SoundSwitch.sln -c Debug`.
2. Select different WAV files for mute and unmute and preview each.
3. Toggle the microphone with the existing hotkey and verify one correct sound per actual state transition.
4. Test Discord and Teams separately during active calls and outside calls.
5. Confirm an app that is already muted remains muted when Windows is muted, and vice versa.
6. Confirm closing or crashing an app does not block the Windows microphone hotkey.

## 11. Decisions

| # | Decision | Rationale |
|---|---|---|
| 1 | Reuse `CachedSound` and `PlaySoundJob`. | Existing audio decoding and playback infrastructure already serves notification sounds. |
| 2 | Keep general notification sound separate from microphone mute/unmute sounds. | The user needs independent microphone sounds without changing device/profile notifications. |
| 3 | Require positively confirmed active-call and current self-mute state before synchronizing. | Process detection plus blind shortcut toggles can unmute an app or change state outside a call. |
| 4 | Prefer state-setting APIs or app-specific IPC over synthetic keypresses. | Idempotent set-state behaviour avoids toggle races and feedback loops. |

## 12. Future work

- Validate the exact Discord desktop IPC/voice-state capabilities and Microsoft Teams desktop integration options.
- If a supported state-aware integration is unavailable for either client, document the limitation and consider an opt-in best-effort mode only after explicit user approval.


## 13. Client integration investigation (2026-12-31)

### Microsoft Teams

- The supported desktop user control documented by Microsoft is the meeting UI and the keyboard shortcut `Ctrl+Shift+M`; this is a toggle, not an idempotent set-state operation.
- Microsoft retired the legacy third-party desktop meeting/call-control integration on 30 June 2026. New integrations must not depend on that removed, unpublished interface.
- No supported public desktop API was identified that lets an unrelated local process reliably query both active-call state and the local user's Teams mute state, then set that state.
- Decision: do not implement Teams synchronization through blind shortcut injection, UI scraping, undocumented internal APIs, or the retired integration. Keep Teams unsupported until Microsoft documents a supported state-aware local integration.

References:
- https://support.microsoft.com/en-us/teams/meetings/mute-and-unmute-your-mic-in-microsoft-teams
- https://mc.merill.net/message/MC1266901

### Discord

- Discord documents a local Windows named-pipe RPC transport (`\\\\?\\pipe\\discord-ipc-{n}`).
- The documented RPC surface includes `GET_SELECTED_VOICE_CHANNEL`, `GET_VOICE_SETTINGS` (including the local `mute` flag), `VOICE_CONNECTION_STATUS`, and `VOICE_SETTINGS_UPDATE`. These provide a promising basis for determining voice-channel presence and observing self-mute state without relying on process presence.
- RPC commands require an authenticated Discord application. The documented flow uses an application client ID and user authorization; access for unapproved apps is restricted to approved testers. The owner must create/register a Discord Developer application and add their account as a tester during development.
- The RPC reference also documents `SET_VOICE_SETTINGS` with a `mute` field, but the newer Discord Social SDK release notes describe read-only voice-settings access added to RPC in September 2026. The actual write capability and behaviour must therefore be verified against the installed Discord desktop client before enabling synchronization. Do not assume a write succeeds merely because the command appears in the reference.
- Decision: Discord is the first viable integration candidate. Implement a read-only probe first: connect, authenticate, query selected voice channel and voice settings, subscribe to state/connection updates, and log only availability, call-state and mute-state transitions. Do not write mute state until the probe confirms the supported contract on the user's client.

References:
- https://discord.com/developers/docs/topics/rpc
- https://discord.com/developers/docs/social-sdk/release_notes.html

### Next validation step

Create a Discord Developer application for Parzival, add the owner's Discord account as a tester, and provide only the application's public Client ID. Never commit or share the application client secret or OAuth tokens. Then build a small read-only IPC probe and validate the event lifecycle before integrating it with the Windows microphone transition pipeline.


## 14. Teams-first implementation plan (2026-12-31)

The repository owner has explicitly prioritised the **Microsoft Teams desktop application** over Discord. Work is therefore being developed on the separate branch `feature/teams-microphone-sync`, based on `feature/microphone-sync-sounds`. The latter remains unchanged as the known-good fallback.

The earlier Teams decision above is refined as follows:

- Do not use the retired third-party API or blind keyboard shortcuts.
- Investigate a read-only, best-effort local observer for the new Teams desktop client.
- Use Teams local log events only as candidate evidence for meeting lifecycle. Track call identifiers where present, handle log rotation and process exit, and expire stale state. A running process or microphone-capture registry timestamp alone must never mean “in a meeting”.
- Investigate Windows UI Automation for the visible meeting toolbar's accessible mute/unmute control. Treat a missing, ambiguous, inaccessible, or unrecognised control as **Unknown**, not as muted or unmuted. This may require the Teams window to be available and may be affected by UI language or client updates.
- Treat the Windows microphone capture registry timestamps only as supporting diagnostics; they indicate microphone capture activity, not Teams meeting or self-mute state.
- The initial implementation is diagnostic and read-only. It must not click Teams controls, send shortcuts, change endpoint state, or synchronise mute in either direction.
- Only after real-world validation on the owner's Teams desktop client may we design an opt-in synchronisation path. Any future control path must establish active meeting and current local mute state, and must avoid toggling when state is unknown.

A community project, Teams2HA (`https://github.com/jimmyeao/TEAMS2HA`), provides implementation leads for log-based meeting lifecycle observation and UI Automation-based mute-state observation. These are undocumented client behaviours, not Microsoft-supported APIs; they are research leads and must be independently validated. Its reported UI scraping limitations (visible window requirement and locale-sensitive accessible names) are explicit risks.

### First implementation milestone

Build an isolated Teams diagnostic service with tri-state meeting and mute observations, conservative failure behaviour, structured local logging, and deterministic lifecycle cleanup. Keep it outside the hotkey/microphone mutation path until validation is complete. Discord is deferred.


### Implementation progress

- Added `TeamsDesktopObserver` as a read-only service. It detects the new Teams process, tails the current Teams log, tracks active call identifiers, and handles log rotation and process exit.
- Registered the observer in the application composition root and start/dispose lifecycle.
- The observer logs only process and meeting lifecycle transitions. It does not log call contents or identifiers.
- It deliberately does **not** infer Teams mute state from the log file: modern Teams does not reliably emit local mute-state changes there.
- Windows UI Automation mute observation is not yet implemented. Until that is added and validated, the mute state remains unknown and no synchronisation action is possible.
- GitHub did not report a workflow run for the observer commits, so a successful build has not yet been confirmed. Validation must include a Windows build and a real Teams desktop meeting.
