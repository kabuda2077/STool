using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STool.App.DesignSystem.Controls;
using STool.Core.AI;
using STool.Core.Configuration;
using STool.Core.Security;

namespace STool.App.ViewModels;

public sealed partial class AiConnectionItemViewModel : ObservableObject
{
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#666672"));
    private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#C9372C"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#B45309"));

    private readonly AiConnectionClient _aiClient;
    private readonly PortableSecretProtector _protector;
    private readonly Action<AiConnectionItemViewModel> _onToggleRequested;
    private readonly Action<AiConnectionItemViewModel> _onSaved;
    private readonly Action<AiConnectionItemViewModel> _onDeleteRequested;
    private readonly Action<AiConnectionItemViewModel> _onDiscardAndContinue;
    private readonly Action<AiConnectionItemViewModel> _onSaveAndContinue;
    private readonly Action<string, FeedbackTone> _showFeedback;

    private AiConnectionProfile _savedProfile;
    private string _savedPlainKey;
    private bool _keyWasMissingOnLoad;
    private bool _isLoadingDraft;

    public AiConnectionItemViewModel(
        AiConnectionProfile profile,
        AiConnectionClient aiClient,
        PortableSecretProtector protector,
        Action<AiConnectionItemViewModel> onToggleRequested,
        Action<AiConnectionItemViewModel> onSaved,
        Action<AiConnectionItemViewModel> onDeleteRequested,
        Action<AiConnectionItemViewModel> onDiscardAndContinue,
        Action<AiConnectionItemViewModel> onSaveAndContinue,
        Action<string, FeedbackTone> showFeedback)
    {
        _savedProfile = profile.Clone();
        _aiClient = aiClient;
        _protector = protector;
        _onToggleRequested = onToggleRequested;
        _onSaved = onSaved;
        _onDeleteRequested = onDeleteRequested;
        _onDiscardAndContinue = onDiscardAndContinue;
        _onSaveAndContinue = onSaveAndContinue;
        _showFeedback = showFeedback;

        PresetOptions = AiPresetCatalog.All
            .Select(p => new SelectOption(p.Id, p.Name))
            .ToList();

        var unprotect = _protector.Unprotect(_savedProfile.EncryptedApiKey);
        if (unprotect.Status == SecretUnprotectStatus.KeyMissing || unprotect.Status == SecretUnprotectStatus.Corrupted)
        {
            _keyWasMissingOnLoad = true;
            _savedPlainKey = string.Empty;
            InlineStatusText = unprotect.WarningMessage ?? "无法解密已存 API Key";
            InlineStatusBrush = WarningBrush;
        }
        else
        {
            _savedPlainKey = unprotect.Value;
        }

        LoadDraftFromSaved();
    }

    public string Id => _savedProfile.Id;
    public IReadOnlyList<SelectOption> PresetOptions { get; }
    public ObservableCollection<string> TranslationModelSuggestions { get; } = [];
    public ObservableCollection<string> VisionModelSuggestions { get; } = [];

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _showUnsavedGuard;
    [ObservableProperty] private bool _isTested;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isKeyVisible;
    [ObservableProperty] private bool _canDelete = true;
    [ObservableProperty] private bool _showTopDivider;

    [ObservableProperty] private string _draftPresetId = AiPresetCatalog.CustomId;
    [ObservableProperty] private string _draftName = string.Empty;
    [ObservableProperty] private string _draftBaseUrl = string.Empty;
    [ObservableProperty] private string _draftApiKey = string.Empty;
    [ObservableProperty] private string _draftTranslationModel = string.Empty;
    [ObservableProperty] private string _draftVisionModel = string.Empty;

    [ObservableProperty] private string? _urlError;
    [ObservableProperty] private string? _keyError;
    [ObservableProperty] private string _inlineStatusText = string.Empty;
    [ObservableProperty] private IBrush _inlineStatusBrush = MutedBrush;

    public bool IsCustomPreset => string.Equals(DraftPresetId, AiPresetCatalog.CustomId, StringComparison.OrdinalIgnoreCase);
    public string VisionPlaceholder => AiPresetCatalog.GetById(DraftPresetId).VisionPlaceholder;
    public char? PasswordChar => IsKeyVisible ? null : '•';
    public bool IsKeyHidden => !IsKeyVisible;
    public double ChevronRotation => IsExpanded ? 180.0 : 0.0;
    public bool HasUrlError => !string.IsNullOrEmpty(UrlError);
    public bool HasKeyError => !string.IsNullOrEmpty(KeyError);
    public bool ShowRowSaveActions => IsDirty && !ShowUnsavedGuard;

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ChevronRotation));
    partial void OnUrlErrorChanged(string? value) => OnPropertyChanged(nameof(HasUrlError));
    partial void OnKeyErrorChanged(string? value) => OnPropertyChanged(nameof(HasKeyError));
    partial void OnShowUnsavedGuardChanged(bool value) => OnPropertyChanged(nameof(ShowRowSaveActions));

    public string DisplayName => string.IsNullOrWhiteSpace(_savedProfile.Name)
        ? AiPresetCatalog.GetById(_savedProfile.PresetId).Name
        : _savedProfile.Name;

    public string SummarySubtitle
    {
        get
        {
            var trans = string.IsNullOrWhiteSpace(_savedProfile.TranslationModel) ? "未设" : _savedProfile.TranslationModel;
            return string.IsNullOrWhiteSpace(_savedProfile.VisionModel)
                ? $"翻译：{trans}"
                : $"翻译：{trans} · 视觉：{_savedProfile.VisionModel}";
        }
    }

    public string BadgeText
    {
        get
        {
            if (IsDirty) return "未保存";
            if (_keyWasMissingOnLoad) return "密钥缺失";
            if (string.IsNullOrWhiteSpace(_savedPlainKey) && !PortableSecretProtector.IsEncryptedValue(_savedProfile.EncryptedApiKey))
                return "待填写";
            if (IsTested) return "已连通";
            return "待测试";
        }
    }

    public bool ShowBadgeDot => IsDirty || _keyWasMissingOnLoad || IsTested;

    public IBrush BadgeDotBrush =>
        IsDirty || _keyWasMissingOnLoad ? WarningBrush :
        IsTested ? SuccessBrush : MutedBrush;

    private static readonly IBrush WarningSoftBrush = new SolidColorBrush(Color.Parse("#FFFBEB"));
    private static readonly IBrush SuccessSoftBrush = new SolidColorBrush(Color.Parse("#ECFDF3"));
    private static readonly IBrush NeutralSoftBrush = new SolidColorBrush(Color.Parse("#EFEFF3"));

    public IBrush BadgeBackground =>
        IsDirty || _keyWasMissingOnLoad ? WarningSoftBrush :
        IsTested ? SuccessSoftBrush :
        NeutralSoftBrush;

    public IBrush BadgeForeground =>
        IsDirty || _keyWasMissingOnLoad ? WarningBrush :
        IsTested ? SuccessBrush : MutedBrush;

    public AiConnectionProfile SavedProfile => _savedProfile;

    public bool HasVisionModel => !string.IsNullOrWhiteSpace(_savedProfile.VisionModel);
    public bool HasTranslationModel => !string.IsNullOrWhiteSpace(_savedProfile.TranslationModel);

    partial void OnDraftPresetIdChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomPreset));
        OnPropertyChanged(nameof(VisionPlaceholder));

        if (_isLoadingDraft) return;

        var preset = AiPresetCatalog.GetById(value);
        if (!string.Equals(value, AiPresetCatalog.CustomId, StringComparison.OrdinalIgnoreCase))
        {
            DraftName = preset.Name;
            DraftBaseUrl = preset.DefaultBaseUrl;
            DraftTranslationModel = preset.DefaultTranslationModel;
            DraftVisionModel = preset.DefaultVisionModel;
        }
        else if (string.IsNullOrWhiteSpace(DraftName) ||
                 AiPresetCatalog.All.Any(p => string.Equals(p.Name, DraftName, StringComparison.Ordinal)))
        {
            DraftName = "自定义连接";
        }

        RefreshPresetSuggestions(preset);
        RecomputeDirty();
    }

    partial void OnDraftNameChanged(string value)
    {
        if (!_isLoadingDraft) RecomputeDirty();
    }

    partial void OnDraftBaseUrlChanged(string value)
    {
        UrlError = null;
        if (!_isLoadingDraft) RecomputeDirty();
    }

    partial void OnDraftApiKeyChanged(string value)
    {
        KeyError = null;
        if (!_isLoadingDraft) RecomputeDirty();
    }

    partial void OnDraftTranslationModelChanged(string value)
    {
        if (!_isLoadingDraft) RecomputeDirty();
    }

    partial void OnDraftVisionModelChanged(string value)
    {
        if (!_isLoadingDraft) RecomputeDirty();
    }

    partial void OnIsKeyVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(PasswordChar));
        OnPropertyChanged(nameof(IsKeyHidden));
    }

    partial void OnIsDirtyChanged(bool value)
    {
        if (!value)
        {
            ShowUnsavedGuard = false;
        }

        OnPropertyChanged(nameof(ShowRowSaveActions));
        NotifySummaryChanged();
    }

    partial void OnIsTestedChanged(bool value) => NotifySummaryChanged();

    private void LoadDraftFromSaved()
    {
        _isLoadingDraft = true;
        try
        {
            DraftPresetId = _savedProfile.PresetId;
            DraftName = DisplayName;
            DraftBaseUrl = _savedProfile.BaseUrl;
            DraftApiKey = _savedPlainKey;
            DraftTranslationModel = _savedProfile.TranslationModel;
            DraftVisionModel = _savedProfile.VisionModel;
            UrlError = null;
            KeyError = null;
            RefreshPresetSuggestions(AiPresetCatalog.GetById(_savedProfile.PresetId));
            IsDirty = false;
        }
        finally
        {
            _isLoadingDraft = false;
        }

        NotifySummaryChanged();
    }

    private void RefreshPresetSuggestions(AiPresetDefinition preset, IEnumerable<string>? fetchedModels = null)
    {
        TranslationModelSuggestions.Clear();
        VisionModelSuggestions.Clear();

        var mergedTrans = new List<string>();
        var mergedVision = new List<string>();

        mergedTrans.AddRange(preset.RecommendedTranslationModels);
        mergedVision.AddRange(preset.RecommendedVisionModels);

        if (fetchedModels is not null)
        {
            foreach (var m in fetchedModels)
            {
                if (!mergedTrans.Contains(m, StringComparer.OrdinalIgnoreCase))
                    mergedTrans.Add(m);
                if (!mergedVision.Contains(m, StringComparer.OrdinalIgnoreCase))
                    mergedVision.Add(m);
            }
        }

        foreach (var m in mergedTrans) TranslationModelSuggestions.Add(m);
        foreach (var m in mergedVision) VisionModelSuggestions.Add(m);
    }

    private void RecomputeDirty()
    {
        var dirty =
            !string.Equals(DraftPresetId, _savedProfile.PresetId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(DraftName.Trim(), DisplayName, StringComparison.Ordinal) ||
            !string.Equals(DraftBaseUrl.Trim(), _savedProfile.BaseUrl, StringComparison.Ordinal) ||
            !string.Equals(DraftApiKey.Trim(), _savedPlainKey, StringComparison.Ordinal) ||
            !string.Equals(DraftTranslationModel.Trim(), _savedProfile.TranslationModel, StringComparison.Ordinal) ||
            !string.Equals(DraftVisionModel.Trim(), _savedProfile.VisionModel, StringComparison.Ordinal);

        IsDirty = dirty;
        if (dirty)
        {
            IsTested = false;
        }
    }

    private void NotifySummaryChanged()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(SummarySubtitle));
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(ShowBadgeDot));
        OnPropertyChanged(nameof(BadgeDotBrush));
        OnPropertyChanged(nameof(BadgeBackground));
        OnPropertyChanged(nameof(BadgeForeground));
    }

    [RelayCommand]
    private void ToggleExpand() => _onToggleRequested(this);

    [RelayCommand]
    private void ToggleKeyVisibility() => IsKeyVisible = !IsKeyVisible;

    [RelayCommand]
    private async Task FetchModelsAsync()
    {
        if (IsBusy) return;
        if (!ValidateForNetwork(requireKey: true)) return;

        IsBusy = true;
        InlineStatusText = "正在获取模型…";
        InlineStatusBrush = MutedBrush;

        try
        {
            var result = await _aiClient.FetchModelsAsync(DraftBaseUrl, DraftApiKey);
            if (result.Success)
            {
                RefreshPresetSuggestions(AiPresetCatalog.GetById(DraftPresetId), result.Models);
                InlineStatusText = result.Message;
                InlineStatusBrush = SuccessBrush;
            }
            else
            {
                InlineStatusText = result.Message;
                InlineStatusBrush = DangerBrush;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (IsBusy) return;
        if (!ValidateForNetwork(requireKey: true)) return;

        var modelToTest = !string.IsNullOrWhiteSpace(DraftTranslationModel)
            ? DraftTranslationModel
            : DraftVisionModel;

        if (string.IsNullOrWhiteSpace(modelToTest))
        {
            InlineStatusText = "请先填写翻译模型或视觉模型";
            InlineStatusBrush = DangerBrush;
            return;
        }

        IsBusy = true;
        InlineStatusText = "正在测试连接…";
        InlineStatusBrush = MutedBrush;

        try
        {
            var result = await _aiClient.TestConnectionAsync(DraftBaseUrl, DraftApiKey, modelToTest);
            if (result.Success)
            {
                IsTested = true;
                InlineStatusText = result.Message;
                InlineStatusBrush = SuccessBrush;
            }
            else
            {
                IsTested = false;
                InlineStatusText = result.Message;
                InlineStatusBrush = DangerBrush;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelDraft()
    {
        LoadDraftFromSaved();
        ShowUnsavedGuard = false;
        InlineStatusText = string.Empty;
    }

    [RelayCommand]
    private void SaveDraft()
    {
        TryCommitDraft();
    }

    [RelayCommand]
    private void DeleteConnection()
    {
        _onDeleteRequested(this);
    }

    [RelayCommand]
    private void DiscardAndContinue()
    {
        CancelDraft();
        _onDiscardAndContinue(this);
    }

    [RelayCommand]
    private void SaveAndContinue()
    {
        if (TryCommitDraft())
        {
            _onSaveAndContinue(this);
        }
    }

    public bool TryCommitDraft()
    {
        var check = AiConnectionClient.ValidateEndpoint(DraftBaseUrl, DraftApiKey, requireKey: false);
        if (!check.Valid)
        {
            UrlError = check.ErrorMessage;
            return false;
        }

        var preset = AiPresetCatalog.GetById(DraftPresetId);
        var resolvedName = string.IsNullOrWhiteSpace(DraftName) ? preset.Name : DraftName.Trim();
        var trimmedKey = DraftApiKey.Trim();

        // Guardrail (ARCHITECTURE.md §2.1): if secure.key was missing on load and user did not enter
        // a new key, preserve the existing ciphertext rather than wiping it!
        string encryptedKey;
        if (string.IsNullOrEmpty(trimmedKey) && _keyWasMissingOnLoad &&
            PortableSecretProtector.IsEncryptedValue(_savedProfile.EncryptedApiKey))
        {
            encryptedKey = _savedProfile.EncryptedApiKey;
        }
        else
        {
            encryptedKey = _protector.Protect(trimmedKey);
            _savedPlainKey = trimmedKey;
            _keyWasMissingOnLoad = false;
        }

        _savedProfile = new AiConnectionProfile
        {
            Id = _savedProfile.Id,
            PresetId = DraftPresetId,
            Name = resolvedName,
            BaseUrl = check.NormalizedUrl!,
            EncryptedApiKey = encryptedKey,
            TranslationModel = DraftTranslationModel.Trim(),
            VisionModel = DraftVisionModel.Trim()
        };

        LoadDraftFromSaved();
        ShowUnsavedGuard = false;
        _onSaved(this);
        _showFeedback("连接已保存", FeedbackTone.Normal);
        return true;
    }

    private bool ValidateForNetwork(bool requireKey)
    {
        UrlError = null;
        KeyError = null;

        var urlCheck = AiConnectionClient.ValidateEndpoint(DraftBaseUrl, DraftApiKey, requireKey: false);
        if (!urlCheck.Valid)
        {
            UrlError = urlCheck.ErrorMessage;
            return false;
        }

        if (requireKey && string.IsNullOrWhiteSpace(DraftApiKey))
        {
            KeyError = "请先填写 API Key";
            return false;
        }

        return true;
    }
}
