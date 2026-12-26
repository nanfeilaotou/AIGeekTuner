using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.ViewModels;

public sealed partial class SessionsViewModel
{
    private string? _displayedVoiceIdentity;

    public void PlaySpokenSummary() => BeginVoice(play: true);

    // 预生成和播放只使用当前展示的、通过本机复核的版本。不能用刚查到的另一份报告标识来缓存旧文本。
    private void BeginVoice(bool play)
    {
        if (!CanUseVoice || (play && (_opening || IsRecording)) ||
            VoiceState is VoicePlaybackState.Generating or VoicePlaybackState.Playing ||
            string.IsNullOrWhiteSpace(SpokenSummary) || CurrentDetailSessionId is not { } id ||
            _displayedVoiceIdentity is not { } identity) return;

        var configuration = _voiceSnapshot();
        if (!play && (string.IsNullOrWhiteSpace(configuration.Endpoint) || _analysisStore.HasCachedVoice(id, identity)))
            return;
        var text = SpokenSummary;
        var version = Interlocked.Read(ref _sessionOperationVersion);
        var operation = new CancellationTokenSource();
        var token = operation.Token;
        _voiceCancellation = operation;
        _activeVoiceSessionId = id;
        _voiceFailureText = null;
        VoiceState = VoicePlaybackState.Generating;

        bool OwnsPresentation() => !token.IsCancellationRequested && CurrentDetailSessionId == id
            && Interlocked.Read(ref _sessionOperationVersion) == version && ReferenceEquals(_voiceCancellation, operation);
        bool OwnsCache() => identity == _analysisStore.TryGetAnalysisIdentity(id) && _store.Exists(id);

        _ = Task.Run(async () =>
        {
            string? failure = null;
            try
            {
                if (!OwnsPresentation() || !_settingsService.Current.Voice.Enabled) return;
                if (!OwnsCache()) { failure = "报告已更新，请重新打开。"; return; }
                var wav = play ? _analysisStore.TryLoadVoiceWav(id, identity) : null;
                if (wav == null)
                {
                    var result = await _voiceService.SynthesizeAsync(text, configuration, token);
                    if (!OwnsPresentation() || !_settingsService.Current.Voice.Enabled) return;
                    if (!result.Succeeded || result.WavBytes == null)
                    {
                        failure = play ? "语音播放失败" : "语音预生成失败，播放时会重试";
                        return;
                    }
                    wav = result.WavBytes;
                    if (!OwnsCache() || !_analysisStore.TrySaveVoiceWav(id, wav, identity))
                    {
                        failure = "报告已更新，请重新打开。";
                        return;
                    }
                }
                if (!play || !OwnsPresentation() || !OwnsCache() || !_settingsService.Current.Voice.Enabled) return;
                RunOnUiThread(() => { if (OwnsPresentation()) VoiceState = VoicePlaybackState.Playing; });
                if (OwnsPresentation()) _wavPlayback.PlayWav(wav);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception)
            {
                ExceptionLogWriter.Write(exception, "Session voice");
                failure = play ? "语音播放失败" : "语音预生成失败，播放时会重试";
            }
            finally
            {
                RunOnUiThread(() =>
                {
                    if (!OwnsPresentation()) return;
                    _voiceCancellation = null;
                    _activeVoiceSessionId = null;
                    _voiceFailureText = failure;
                    if (failure != null && play)
                    {
                        HasError = true;
                        ErrorText = failure == "语音播放失败" ? "无法播放当前摘要，请检查语音服务与音频配置。" : failure;
                    }
                    VoiceState = failure == null ? VoicePlaybackState.Idle : VoicePlaybackState.Error;
                    OnPropertyChanged(nameof(IsCurrentDetailVoiceBusy));
                });
                operation.Dispose();
            }
        });
    }

    private void CancelVoiceOperation()
    {
        var operation = Interlocked.Exchange(ref _voiceCancellation, null);
        if (operation == null) return;
        try { operation.Cancel(); }
        catch (ObjectDisposedException) { }
        _activeVoiceSessionId = null;
        VoiceState = VoicePlaybackState.Idle;
        OnPropertyChanged(nameof(IsCurrentDetailVoiceBusy));
    }

    private void RunOnUiThread(Action action)
    {
        var context = _uiSynchronizationContext;
        if (context is null || Environment.CurrentManagedThreadId == _uiThreadId)
        {
            action();
            return;
        }

        context.Post(static state =>
        {
            try
            {
                ((Action)state!).Invoke();
            }
            catch (Exception exception)
            {
                // Post 回调逃逸异常会变成 UI 线程未处理异常——留痕即可。
                Services.Diagnostics.ExceptionLogWriter.Write(exception, "Sessions voice UI state");
            }
        }, action);
    }
}
