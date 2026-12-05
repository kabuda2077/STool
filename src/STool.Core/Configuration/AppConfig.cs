using System.Text.Json.Serialization;

namespace STool.Core.Configuration;

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Win = 8
}

public sealed class HotkeyBinding
{
    public HotkeyModifiers Modifiers { get; set; }
    public uint VirtualKey { get; set; }

    public HotkeyBinding()
    {
    }

    public HotkeyBinding(HotkeyModifiers modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    [JsonIgnore]
    public bool IsEmpty => VirtualKey == 0;

    public string ToDisplayString()
    {
        if (IsEmpty)
        {
            return "未设置";
        }

        var parts = new List<string>(5);
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(FormatVirtualKey(VirtualKey));
        return string.Join(" + ", parts);
    }

    public HotkeyBinding Clone() => new(Modifiers, VirtualKey);

    public bool ValueEquals(HotkeyBinding? other) =>
        other is not null && Modifiers == other.Modifiers && VirtualKey == other.VirtualKey;

    public static string FormatVirtualKey(uint vk) => vk switch
    {
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        0x20 => "Space",
        0x0D => "Enter",
        0x09 => "Tab",
        0x08 => "Backspace",
        0x2E => "Delete",
        0x2D => "Insert",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => $"0x{vk:X2}"
    };
}

public enum HotkeyAction
{
    Screenshot = 1,
    Translate = 2,
    Clipboard = 3,
    LanTransfer = 4,
    Settings = 5
}

public sealed class HotkeySettings
{
    public HotkeyBinding Screenshot { get; set; } = new(HotkeyModifiers.Alt, 0x31);
    public HotkeyBinding Translate { get; set; } = new(HotkeyModifiers.Alt, 0x32);
    public HotkeyBinding Clipboard { get; set; } = new(HotkeyModifiers.Alt, 0x33);
    public HotkeyBinding LanTransfer { get; set; } = new(HotkeyModifiers.Alt, 0x34);
    public HotkeyBinding Settings { get; set; } = new(HotkeyModifiers.Alt, 0x35);

    public static HotkeySettings CreateDefaults() => new();

    public HotkeyBinding Get(HotkeyAction action) => action switch
    {
        HotkeyAction.Screenshot => Screenshot,
        HotkeyAction.Translate => Translate,
        HotkeyAction.Clipboard => Clipboard,
        HotkeyAction.LanTransfer => LanTransfer,
        HotkeyAction.Settings => Settings,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public void Set(HotkeyAction action, HotkeyBinding binding)
    {
        switch (action)
        {
            case HotkeyAction.Screenshot: Screenshot = binding; break;
            case HotkeyAction.Translate: Translate = binding; break;
            case HotkeyAction.Clipboard: Clipboard = binding; break;
            case HotkeyAction.LanTransfer: LanTransfer = binding; break;
            case HotkeyAction.Settings: Settings = binding; break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    public HotkeySettings Clone() => new()
    {
        Screenshot = Screenshot.Clone(),
        Translate = Translate.Clone(),
        Clipboard = Clipboard.Clone(),
        LanTransfer = LanTransfer.Clone(),
        Settings = Settings.Clone()
    };
}

public sealed class GeneralSettings
{
    public bool AutoStart { get; set; }
    public bool HideTrayIcon { get; set; }
    public bool EnableDiagnosticLog { get; set; }
    public HotkeySettings Hotkeys { get; set; } = HotkeySettings.CreateDefaults();
}

public sealed class ClipboardSettings
{
    public bool Enabled { get; set; } = true;
    public int MaxHistoryItems { get; set; } = 1000;
    public List<string> ExcludedApps { get; set; } = ["KeePass.exe", "1Password.exe"];
}

public enum OcrEngineKind
{
    WindowsLocal,
    AiVision
}

public enum TranslationEngineKind
{
    Bing,
    Ai
}

public enum TranslationLanguageMode
{
    AutoZhEn,
    ToZh,
    ToEn,
    ToJa,
    ToKo
}

public sealed class RecognitionTranslationSettings
{
    public OcrEngineKind OcrEngine { get; set; } = OcrEngineKind.WindowsLocal;
    public string? OcrConnectionId { get; set; }
    public bool FallbackToLocalOcr { get; set; } = true;

    public TranslationEngineKind TranslationEngine { get; set; } = TranslationEngineKind.Bing;
    public string? TranslationConnectionId { get; set; }
    public TranslationLanguageMode DefaultLanguage { get; set; } = TranslationLanguageMode.AutoZhEn;
}

public sealed class AiConnectionProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public string PresetId { get; set; } = AiPresetCatalog.CustomId;
    public string BaseUrl { get; set; } = string.Empty;
    public string EncryptedApiKey { get; set; } = string.Empty;
    public string TranslationModel { get; set; } = string.Empty;
    public string VisionModel { get; set; } = string.Empty;

    public AiConnectionProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        PresetId = PresetId,
        BaseUrl = BaseUrl,
        EncryptedApiKey = EncryptedApiKey,
        TranslationModel = TranslationModel,
        VisionModel = VisionModel
    };
}

public sealed record AiPresetDefinition(
    string Id,
    string Name,
    string DefaultBaseUrl,
    string DefaultTranslationModel,
    string DefaultVisionModel,
    string VisionPlaceholder,
    IReadOnlyList<string> RecommendedTranslationModels,
    IReadOnlyList<string> RecommendedVisionModels);

public static class AiPresetCatalog
{
    public const string ZhipuId = "zhipu";
    public const string BailianId = "bailian";
    public const string VolcId = "volc";
    public const string DeepSeekId = "deepseek";
    public const string OpenAiId = "openai";
    public const string CustomId = "custom";

    public static IReadOnlyList<AiPresetDefinition> All { get; } =
    [
        new(
            ZhipuId,
            "智谱 BigModel",
            "https://open.bigmodel.cn/api/paas/v4",
            "glm-4-flash",
            "glm-4v-flash",
            "输入或下拉选择视觉模型（可选）",
            ["glm-4-flash", "glm-4.7-flash", "glm-4-plus"],
            ["glm-4v-flash", "glm-4v-plus"]),
        new(
            BailianId,
            "阿里云百炼",
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            "qwen-mt-flash",
            "qwen-vl-ocr",
            "输入或下拉选择视觉模型（可选）",
            ["qwen-mt-flash", "qwen-mt-lite", "qwen-flash", "qwen-plus"],
            ["qwen-vl-ocr", "qwen-vl-plus", "qwen-vl-max"]),
        new(
            VolcId,
            "火山方舟",
            "https://ark.cn-beijing.volces.com/api/v3",
            "doubao-1-5-lite-32k",
            "doubao-1-5-vision-lite",
            "输入推理接入点或视觉模型 ID",
            ["doubao-1-5-lite-32k", "doubao-1-5-pro-32k"],
            ["doubao-1-5-vision-lite", "doubao-1-5-vision-pro"]),
        new(
            DeepSeekId,
            "DeepSeek",
            "https://api.deepseek.com",
            "deepseek-chat",
            string.Empty,
            "DeepSeek 暂不提供通用视觉 OCR 模型",
            ["deepseek-chat", "deepseek-reasoner"],
            []),
        new(
            OpenAiId,
            "OpenAI",
            "https://api.openai.com/v1",
            "gpt-4o-mini",
            "gpt-4o-mini",
            "输入或下拉选择视觉模型（可选）",
            ["gpt-4o-mini", "gpt-4o", "gpt-4.1-mini"],
            ["gpt-4o-mini", "gpt-4o"]),
        new(
            CustomId,
            "自定义连接",
            string.Empty,
            string.Empty,
            string.Empty,
            "输入或下拉选择视觉模型（可选）",
            [],
            [])
    ];

    public static AiPresetDefinition GetById(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[^1];
}

public sealed class LanSettings
{
    public string ReceiveDirectory { get; set; } = string.Empty;
    public int PreferredPort { get; set; } = 17654;
}

public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 2;
    public GeneralSettings General { get; set; } = new();
    public ClipboardSettings Clipboard { get; set; } = new();
    public RecognitionTranslationSettings RecognitionTranslation { get; set; } = new();
    public List<AiConnectionProfile> AiConnections { get; set; } = [];
    public LanSettings Lan { get; set; } = new();

    public static AppConfig CreateDefault() => new();
}
