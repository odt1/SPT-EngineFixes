using System;

namespace EngineFixes.Config;

/// <summary>
/// ConfigurationManager metadata attribute shim (read by reflection by BepInEx ConfigurationManager,
/// requiring zero compile-time dependency on ConfigurationManager.dll).
/// </summary>
#pragma warning disable CS0169, CS0649
internal sealed class ConfigurationManagerAttributes
{
    public bool? ShowRangeAsPercent;
    public Action<BepInEx.Configuration.ConfigEntryBase>? CustomDrawer;
    public bool? Browsable;
    public string? Category;
    public object? DefaultValue;
    public bool? HideDefaultButton;
    public bool? HideSettingName;
    public string? Description;
    public string? DispName;
    public int? Order;
    public bool? ReadOnly;
    public bool? IsAdvanced;
    public Func<object, string>? ObjToStr;
    public Func<string, object>? StrToObj;
}
#pragma warning restore CS0169, CS0649
