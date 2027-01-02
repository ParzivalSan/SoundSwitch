/********************************************************************
 * Copyright (C) 2015 Jeroen Pelgrims
 * Copyright (C) 2015-2024 Antoine Aflalo
 *
 * This program is free software; you can redistribute it and/or
 * modify it under the terms of the GNU General Public License
 * as published by the Free Software Foundation; either version 2
 * of the License, or (at your option) any later version.
 ********************************************************************/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Serilog;

namespace SoundSwitch.Services;

/// <summary>
/// Observes the new Microsoft Teams desktop client's local call lifecycle logs.
/// This is deliberately read-only: it never sends input or changes audio state.
/// </summary>
public sealed class TeamsDesktopObserver : IDisposable
{
    private static readonly TimeSpan RecoveryInterval = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _changeSignal = new(0, 1);
    private FileSystemWatcher _logWatcher;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly HashSet<string> _activeCalls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _callMuteStates = new(StringComparer.OrdinalIgnoreCase);
    private Task _worker;
    private string _currentLogPath;
    private long _position;
    private bool _legacyActiveCall;
    private bool _meetingStateKnown;
    private bool? _lastLoggedMeetingState;
    private bool? _lastLoggedProcessState;
    private bool _disposed;

    public event EventHandler StateChanged;
    private readonly object _stateLock = new();
    private bool? _processRunning;
    private bool? _meetingActive;
    private bool? _microphoneMuted;
    private DateTimeOffset? _lastUpdated;
    private string _availabilityReason = "Waiting for the first Teams check";

    public (bool? ProcessRunning, bool? MeetingActive, bool? MicrophoneMuted, DateTimeOffset? LastUpdated, string AvailabilityReason) GetSnapshot()
    {
        lock (_stateLock)
            return (_processRunning, _meetingActive, _microphoneMuted, _lastUpdated, _availabilityReason);
    }

    private void PublishState(bool? processRunning = null, bool updateProcess = false,
        bool? meetingActive = null, bool updateMeeting = false,
        bool? microphoneMuted = null, bool updateMicrophone = false, string reason = null)
    {
        lock (_stateLock)
        {
            if (updateProcess) _processRunning = processRunning;
            if (updateMeeting) _meetingActive = meetingActive;
            if (updateMicrophone) _microphoneMuted = microphoneMuted;
            if (reason != null) _availabilityReason = reason;
            _lastUpdated = DateTimeOffset.Now;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Starts observing Teams once. Safe to call more than once.
    /// </summary>
    public void Start()
    {
        if (_worker != null)
            return;

        _worker = Task.Run(() => ObserveAsync(_cancellation.Token));
        Log.Information("Teams desktop observer started (read-only diagnostics)");
    }

    private async Task ObserveAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                ObserveOnce();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Teams desktop observer iteration failed");
            }

            try
            {
                await _changeSignal.WaitAsync(RecoveryInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void ObserveOnce()
    {
        var processes = Process.GetProcessesByName("ms-teams");
        var running = processes.Length > 0;
        foreach (var process in processes)
            process.Dispose();
        PublishState(running, updateProcess: true);
        if (_lastLoggedProcessState != running)
        {
            _lastLoggedProcessState = running;
            Log.Information("Teams desktop process {ProcessState}", running ? "detected" : "not detected");
        }

        if (!running)
        {
            ClearCallState();
            PublishState(meetingActive: null, updateMeeting: true, microphoneMuted: null, updateMicrophone: true,
                reason: "Teams is not running");
            _currentLogPath = null;
            _position = 0;
            return;
        }

        var logDirectory = GetLogDirectory();
        if (logDirectory == null || !Directory.Exists(logDirectory))
        {
            PublishState(meetingActive: null, updateMeeting: true, microphoneMuted: null, updateMicrophone: true,
                reason: "Teams local log directory is not available");
            LogOnceUnavailable("Teams local log directory is not available");
            return;
        }

        var latestLog = Directory.EnumerateFiles(logDirectory, "MSTeams*.log")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault();

        if (latestLog == null)
        {
            PublishState(meetingActive: null, updateMeeting: true, microphoneMuted: null, updateMicrophone: true,
                reason: "No Teams desktop log file was found");
            LogOnceUnavailable("No Teams desktop log file was found");
            return;
        }

        EnsureLogWatcher(logDirectory);

        if (!string.Equals(_currentLogPath, latestLog.FullName, StringComparison.OrdinalIgnoreCase))
        {
            // Start at EOF on first attach: historical call lines must not be replayed as
            // a live meeting. On rotation, read the new file from byte zero.
            var isRotation = _currentLogPath != null;
            if (isRotation && File.Exists(_currentLogPath))
                DrainFile(_currentLogPath, ref _position);
        PublishState(meetingActive: IsMeetingStateKnown ? IsInMeeting : null, updateMeeting: true,
            microphoneMuted: GetMicrophoneMuted(), updateMicrophone: true,
            reason: IsMeetingStateKnown ? "Call lifecycle is being read from Teams logs" : "Waiting for a live Teams call event");

            _currentLogPath = latestLog.FullName;
            _position = isRotation ? 0 : latestLog.Length;
            Log.Information("Observing Teams desktop log {LogFile} (rotation: {IsRotation})",
                latestLog.Name, isRotation);
        }

        DrainFile(_currentLogPath, ref _position);
        PublishState(meetingActive: IsMeetingStateKnown ? IsInMeeting : null, updateMeeting: true,
            microphoneMuted: GetMicrophoneMuted(), updateMicrophone: true,
            reason: IsMeetingStateKnown
                ? "Call lifecycle and microphone state are being read from Teams logs"
                : "Waiting for a live Teams call event");
    }


    private void EnsureLogWatcher(string directory)
    {
        if (_logWatcher != null && string.Equals(_logWatcher.Path, directory, StringComparison.OrdinalIgnoreCase))
            return;

        _logWatcher?.Dispose();
        _logWatcher = new FileSystemWatcher(directory, "MSTeams*.log")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        _logWatcher.Changed += (_, _) => SignalLogChange();
        _logWatcher.Created += (_, _) => SignalLogChange();
        _logWatcher.Renamed += (_, _) => SignalLogChange();
    }

    private void SignalLogChange()
    {
        try
        {
            if (_changeSignal.CurrentCount == 0)
                _changeSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // The observer is shutting down.
        }
    }

    private void DrainFile(string path, ref long position)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < position)
            position = 0;

        stream.Seek(position, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        string line;
        while ((line = reader.ReadLine()) != null)
            ProcessLine(line);

        position = stream.Position;
    }

    private void ProcessLine(string line)
    {
        var isMuteChange = line.Contains("reportMuteStateChange for callId: ", StringComparison.Ordinal);
        if (isMuteChange)
        {
            var muteCallId = ExtractCallId(line);
            var muteStateIndex = line.IndexOf("mute state:", StringComparison.Ordinal);
            if (muteCallId != null && muteStateIndex >= 0)
            {
                var value = line.Substring(muteStateIndex + "mute state:".Length).Trim();
                if (bool.TryParse(value, out var muted))
                {
                    var receivedAtUtc = DateTimeOffset.UtcNow;
                    _callMuteStates[muteCallId] = muted;
                    Log.Information(
                        "TeamsMuteEventReceived at {ReceivedAtUtc} callId {CallId} muted {Muted}",
                        receivedAtUtc, muteCallId, muted);
                }
            }
            return;
        }

        var isStart = line.Contains("NotifyCallActive", StringComparison.Ordinal)
            || line.Contains("reportCallActive", StringComparison.Ordinal)
            || line.Contains("reportCallAccepted", StringComparison.Ordinal);
        var isEnd = line.Contains("CallEnded", StringComparison.Ordinal)
            || line.Contains("NotifyCallEnded", StringComparison.Ordinal);

        if (!isStart && !isEnd)
            return;

        var wasInMeeting = IsInMeeting;
        var callId = ExtractCallId(line);

        if (isStart)
        {
            if (callId != null)
            {
                _activeCalls.Add(callId);
                _legacyActiveCall = false;
            }
            else if (_activeCalls.Count == 0)
            {
                _legacyActiveCall = true;
            }
        }
        else if (callId != null)
        {
            _activeCalls.Remove(callId);
            _callMuteStates.Remove(callId);
            if (_activeCalls.Count == 0 && _legacyActiveCall)
                _legacyActiveCall = false;
        }
        else if (_activeCalls.Count == 0)
        {
            _legacyActiveCall = false;
        }

        _meetingStateKnown = true;
        if (wasInMeeting != IsInMeeting)
        {
            _lastLoggedMeetingState = IsInMeeting;
            Log.Information("Teams meeting lifecycle observed: {MeetingState}",
                IsInMeeting ? "active" : "ended");
        }
    }

    private bool IsInMeeting => _legacyActiveCall || _activeCalls.Count > 0;

    private bool? GetMicrophoneMuted()
    {
        if (_activeCalls.Count == 0 || _activeCalls.Any(callId => !_callMuteStates.ContainsKey(callId)))
            return null;

        var states = _activeCalls.Select(callId => _callMuteStates[callId]).Distinct().Take(2).ToArray();
        return states.Length == 1 ? states[0] : null;
    }
    private bool IsMeetingStateKnown => _meetingStateKnown;

    private void ClearCallState()
    {
        if (IsInMeeting)
            Log.Information("Teams process stopped; clearing observed meeting state");

        _activeCalls.Clear();
        _callMuteStates.Clear();
        _legacyActiveCall = false;
        _lastLoggedMeetingState = false;
        _meetingStateKnown = false;
    }

    private bool _unavailableLogged;

    private void LogOnceUnavailable(string reason)
    {
        if (_unavailableLogged)
            return;

        _unavailableLogged = true;
        Log.Debug("{Reason}", reason);
    }

    private static string GetLogDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            return null;

        return Path.Combine(localAppData, "Packages", "MSTeams_8wekyb3d8bbwe",
            "LocalCache", "Microsoft", "MSTeams", "Logs");
    }

    private static string ExtractCallId(string line)
    {
        foreach (var marker in new[] { "callId: ", "fired: " })
        {
            var markerIndex = line.IndexOf(marker, StringComparison.Ordinal);
            if (markerIndex < 0)
                continue;

            var start = markerIndex + marker.Length;
            if (line.Length < start + 36)
                return null;

            var candidate = line.Substring(start, 36);
            if (Guid.TryParse(candidate, out _))
                return candidate;
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cancellation.Cancel();
        try
        {
            _worker?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }

        _logWatcher?.Dispose();
        _changeSignal.Dispose();
        _cancellation.Dispose();
    }
}
