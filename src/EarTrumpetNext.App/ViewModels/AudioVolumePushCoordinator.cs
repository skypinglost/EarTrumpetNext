using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.App.ViewModels;

internal sealed class AudioVolumePushCoordinator(
    Action<string?> reportTransientError,
    Action<double> applyVolumeFromSnapshot,
    Action<bool> applyMuteFromSnapshot)
{
    private readonly record struct PendingVolumePush(Func<Task<AudioCommandResult>> PushAsync, long Sequence);

    private bool _suppressAudioPush;
    private bool _volumePushInFlight;
    private PendingVolumePush? _pendingVolumeToPush;
    private long _volumePushSequence;
    private long _lastCompletedVolumePushSequence;
    private double? _lastSnapshotVolumePercent;
    private bool? _lastSnapshotMuted;

    public bool IsSuppressed => _suppressAudioPush;

    public bool HasActiveVolumePush =>
        _volumePushInFlight ||
        _pendingVolumeToPush.HasValue ||
        _lastCompletedVolumePushSequence < _volumePushSequence;

    public void ApplySnapshot(float snapshotVolume, bool snapshotMuted)
    {
        double newVol = Math.Round(snapshotVolume * 100.0);
        _lastSnapshotVolumePercent = newVol;
        _lastSnapshotMuted = snapshotMuted;

        RunSuppressed(() =>
        {
            if (!HasActiveVolumePush)
            {
                applyVolumeFromSnapshot(newVol);
            }

            applyMuteFromSnapshot(snapshotMuted);
        });
    }

    public void QueueVolumePush(Func<Task<AudioCommandResult>> pushAsync)
    {
        long sequence = ++_volumePushSequence;
        _pendingVolumeToPush = new PendingVolumePush(pushAsync, sequence);
        if (_volumePushInFlight)
        {
            return;
        }

        _ = DrainVolumePushAsync();
    }

    public async Task PushMuteAsync(Func<Task<AudioCommandResult>> pushAsync)
    {
        bool failed = false;
        try
        {
            var result = await pushAsync();
            if (!result.Succeeded)
            {
                failed = true;
                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    reportTransientError(result.Message);
                }
            }
        }
        catch (Exception ex)
        {
            failed = true;
            reportTransientError(ex.Message);
        }

        if (failed && _lastSnapshotMuted.HasValue)
        {
            RunSuppressed(() => applyMuteFromSnapshot(_lastSnapshotMuted.Value));
        }
    }

    private async Task DrainVolumePushAsync()
    {
        _volumePushInFlight = true;
        bool lastWriteFailed = false;
        try
        {
            while (_pendingVolumeToPush.HasValue)
            {
                var pending = _pendingVolumeToPush.Value;
                _pendingVolumeToPush = null;
                lastWriteFailed = false;

                try
                {
                    var result = await pending.PushAsync();
                    if (!result.Succeeded)
                    {
                        lastWriteFailed = true;
                        if (!string.IsNullOrWhiteSpace(result.Message))
                        {
                            reportTransientError(result.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    lastWriteFailed = true;
                    reportTransientError(ex.Message);
                }
                finally
                {
                    if (pending.Sequence > _lastCompletedVolumePushSequence)
                    {
                        _lastCompletedVolumePushSequence = pending.Sequence;
                    }
                }
            }
        }
        finally
        {
            _volumePushInFlight = false;
            if (lastWriteFailed && !HasActiveVolumePush && _lastSnapshotVolumePercent.HasValue)
            {
                RunSuppressed(() => applyVolumeFromSnapshot(_lastSnapshotVolumePercent.Value));
            }
        }
    }

    private void RunSuppressed(Action action)
    {
        bool previous = _suppressAudioPush;
        _suppressAudioPush = true;
        try
        {
            action();
        }
        finally
        {
            _suppressAudioPush = previous;
        }
    }
}
