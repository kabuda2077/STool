using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STool.App.DesignSystem.Controls;
using STool.Core.Configuration;
using STool.Core.Translation;

namespace STool.App.ViewModels;

public sealed partial class TranslationViewModel : ObservableObject, IDisposable
{
    private readonly ConfigStore _configStore;
    private readonly TranslationService _translationService;
    private readonly Func<string, Task<bool>> _copyTextAction;
    private readonly Action _openAiSettingsAction;
    private readonly Action<AppConfig> _configChangedHandler;

    private CancellationTokenSource? _activeCts;
    private string _lastTranslatedSource = string.Empty;
    private int _lastTranslatedEngine = -1;
    private string? _lastTranslatedLang;
    private bool _disposed;

    public event Action<string, FeedbackTone>? FeedbackRequested;
    public event Action? CloseWindowRequested;

    public TranslationViewModel(
        ConfigStore configStore,
        TranslationService translationService,
        Func<string, Task<bool>> copyTextAction,
        Action openAiSettingsAction)
    {
        _configStore = configStore;
        _translationService = translationService;
        _copyTextAction = copyTextAction;
        _openAiSettingsAction = openAiSettingsAction;

        EngineOptions = ["Bing 翻译", "AI 翻译"];
        LanguageOptions =
        [
            new(nameof(TranslationLanguageMode.AutoZhEn), "中英互译"),
            new(nameof(TranslationLanguageMode.ToZh), "译为中文"),
            new(nameof(TranslationLanguageMode.ToEn), "译为英文"),
            new(nameof(TranslationLanguageMode.ToJa), "译为日文"),
            new(nameof(TranslationLanguageMode.ToKo), "译为韩文")
        ];

        SyncDefaultsFromConfig(_configStore.Current);
        _configChangedHandler = cfg => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            // Keep default selections updated only if user has not typed yet.
            if (string.IsNullOrWhiteSpace(SourceText) && string.IsNullOrWhiteSpace(TargetText))
            {
                SyncDefaultsFromConfig(cfg);
            }
        });
        _configStore.ConfigChanged += _configChangedHandler;
    }

    public IReadOnlyList<string> EngineOptions { get; }
    public IReadOnlyList<SelectOption> LanguageOptions { get; }

    [ObservableProperty] private int _selectedEngineIndex;
    [ObservableProperty] private string? _selectedLanguageMode = nameof(TranslationLanguageMode.AutoZhEn);
    [ObservableProperty] private string _sourceText = string.Empty;
    [ObservableProperty] private string _targetText = string.Empty;

    [ObservableProperty] private bool _isTranslating;
    [ObservableProperty] private bool _isBingLoading;
    [ObservableProperty] private bool _isAiStreaming;
    [ObservableProperty] private bool _isStale;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorTitle = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private bool _showCheckConnectionButton;

    public string PrimaryActionText => IsTranslating ? "停止" : "翻译";
    public bool CanClear => !string.IsNullOrEmpty(SourceText) || !string.IsNullOrEmpty(TargetText) || HasError;
    public bool ShowEmptyTarget => !IsBingLoading && !HasError && !IsAiStreaming && string.IsNullOrEmpty(TargetText);
    public bool ShowTargetEditor => !IsBingLoading && !HasError && (!string.IsNullOrEmpty(TargetText) || IsAiStreaming);
    public bool ShowTargetFooter => ShowTargetEditor;
    public bool CanCopyResult => !IsTranslating && !HasError && !string.IsNullOrWhiteSpace(TargetText);
    public double TargetOpacity => IsStale ? 0.52 : 1.0;

    public void SyncDefaultsFromConfig(AppConfig config)
    {
        SelectedEngineIndex = config.RecognitionTranslation.TranslationEngine == TranslationEngineKind.Ai ? 1 : 0;
        SelectedLanguageMode = config.RecognitionTranslation.DefaultLanguage.ToString();
    }

    public void LoadSourceAndTranslate(string text)
    {
        SourceText = text;
        _ = StartTranslationAsync();
    }

    public void CancelActiveTranslation()
    {
        // Only signal cancel here; StartTranslationAsync's finally owns disposing the CTS so awaited tokens never throw ObjectDisposedException.
        try { _activeCts?.Cancel(); } catch { }
    }

    partial void OnSourceTextChanged(string value)
    {
        UpdateStaleState();
        NotifyDerivedStates();
    }

    partial void OnTargetTextChanged(string value) => NotifyDerivedStates();
    partial void OnIsTranslatingChanged(bool value) => NotifyDerivedStates();
    partial void OnIsBingLoadingChanged(bool value) => NotifyDerivedStates();
    partial void OnIsAiStreamingChanged(bool value) => NotifyDerivedStates();
    partial void OnIsStaleChanged(bool value) => OnPropertyChanged(nameof(TargetOpacity));
    partial void OnHasErrorChanged(bool value) => NotifyDerivedStates();

    partial void OnSelectedEngineIndexChanged(int value)
    {
        UpdateStaleState();
        if (!string.IsNullOrWhiteSpace(SourceText) && !IsTranslating && (!string.IsNullOrEmpty(TargetText) || HasError))
        {
            _ = TranslateOrStopAsync();
        }
    }

    partial void OnSelectedLanguageModeChanged(string? value)
    {
        UpdateStaleState();
        if (!string.IsNullOrWhiteSpace(SourceText) && !IsTranslating && !string.IsNullOrEmpty(TargetText))
        {
            _ = TranslateOrStopAsync();
        }
    }

    private void UpdateStaleState()
    {
        if (IsTranslating || string.IsNullOrEmpty(TargetText) || HasError)
        {
            IsStale = false;
            return;
        }

        IsStale =
            !string.Equals(SourceText, _lastTranslatedSource, StringComparison.Ordinal) ||
            SelectedEngineIndex != _lastTranslatedEngine ||
            !string.Equals(SelectedLanguageMode, _lastTranslatedLang, StringComparison.Ordinal);
    }

    private void NotifyDerivedStates()
    {
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(ShowEmptyTarget));
        OnPropertyChanged(nameof(ShowTargetEditor));
        OnPropertyChanged(nameof(ShowTargetFooter));
        OnPropertyChanged(nameof(CanCopyResult));
    }

    [RelayCommand]
    private async Task TranslateOrStopAsync()
    {
        if (IsTranslating)
        {
            CancelActiveTranslation();
            return;
        }

        await StartTranslationAsync();
    }

    private async Task StartTranslationAsync()
    {
        var input = SourceText.Trim();
        if (string.IsNullOrEmpty(input))
        {
            return;
        }

        CancelActiveTranslation();
        var cts = new CancellationTokenSource();
        _activeCts = cts;

        var engine = SelectedEngineIndex == 1 ? TranslationEngineKind.Ai : TranslationEngineKind.Bing;
        var mode = Enum.TryParse<TranslationLanguageMode>(SelectedLanguageMode, out var parsed)
            ? parsed
            : TranslationLanguageMode.AutoZhEn;

        HasError = false;
        ErrorTitle = string.Empty;
        ErrorMessage = string.Empty;
        ShowCheckConnectionButton = false;
        IsStale = false;
        TargetText = string.Empty;
        IsTranslating = true;
        IsBingLoading = engine == TranslationEngineKind.Bing;
        IsAiStreaming = engine == TranslationEngineKind.Ai;

        var builder = new StringBuilder();
        try
        {
            await foreach (var chunk in _translationService.TranslateAsync(input, engine, mode, cts.Token))
            {
                builder.Append(chunk);
                TargetText = builder.ToString();
                if (IsBingLoading)
                {
                    IsBingLoading = false;
                }
            }

            _lastTranslatedSource = SourceText;
            _lastTranslatedEngine = SelectedEngineIndex;
            _lastTranslatedLang = SelectedLanguageMode;
            IsStale = false;
        }
        catch (OperationCanceledException)
        {
            if (builder.Length > 0)
            {
                _lastTranslatedSource = SourceText;
                _lastTranslatedEngine = SelectedEngineIndex;
                _lastTranslatedLang = SelectedLanguageMode;
                FeedbackRequested?.Invoke("已停止", FeedbackTone.Normal);
            }
        }
        catch (TranslationException ex)
        {
            HasError = true;
            ErrorTitle = ex.Kind switch
            {
                TranslationErrorKind.Authentication => "鉴权失败",
                TranslationErrorKind.Configuration => "连接未就绪",
                TranslationErrorKind.RateLimitOrQuota => "请求受限",
                _ => "翻译失败"
            };
            ErrorMessage = ex.Message;
            ShowCheckConnectionButton = engine == TranslationEngineKind.Ai &&
                                        ex.Kind is TranslationErrorKind.Authentication or TranslationErrorKind.Configuration;
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorTitle = "翻译失败";
            ErrorMessage = ex.Message;
            ShowCheckConnectionButton = false;
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                IsTranslating = false;
                IsBingLoading = false;
                IsAiStreaming = false;
                _activeCts = null;
                UpdateStaleState();
            }

            cts.Dispose();
        }
    }

    [RelayCommand]
    private void ClearAll()
    {
        CancelActiveTranslation();
        SourceText = string.Empty;
        TargetText = string.Empty;
        HasError = false;
        IsStale = false;
        _lastTranslatedSource = string.Empty;
    }

    [RelayCommand]
    private async Task CopyResultAsync()
    {
        if (!CanCopyResult) return;
        if (await _copyTextAction(TargetText))
        {
            FeedbackRequested?.Invoke("已复制译文", FeedbackTone.Normal);
        }
        else
        {
            FeedbackRequested?.Invoke("剪贴板被占用，复制失败", FeedbackTone.Danger);
        }
    }

    [RelayCommand]
    private async Task CopyAndCloseAsync()
    {
        if (!CanCopyResult) return;
        if (await _copyTextAction(TargetText))
        {
            CloseWindowRequested?.Invoke();
        }
        else
        {
            FeedbackRequested?.Invoke("剪贴板被占用，复制失败", FeedbackTone.Danger);
        }
    }

    [RelayCommand]
    private void CheckConnection() => _openAiSettingsAction();

    [RelayCommand]
    private async Task RetryAsync() => await StartTranslationAsync();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configStore.ConfigChanged -= _configChangedHandler;
        CancelActiveTranslation();
    }
}
