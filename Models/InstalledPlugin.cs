using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace VstDeleter.Models;

public partial class InstalledPlugin : ObservableObject
{
    [ObservableProperty] private bool _isSelected;

    public string Name { get; }
    public List<string> Formats { get; }
    public string Vendor { get; }
    public string FormatsSummary => string.Join(", ", Formats);

    public string VendorDisplay => string.IsNullOrWhiteSpace(Vendor)
        ? Services.LanguageService.Instance["Vendor_Unknown"]
        : Vendor;

    public InstalledPlugin(string name, List<string> formats, string vendor = "")
    {
        Name = name;
        Formats = formats;
        Vendor = vendor;
    }

    public void RefreshTranslation()
    {
        OnPropertyChanged(nameof(VendorDisplay));
    }
}

public sealed class VendorFilterOption
{
    public string? VendorKey { get; }
    public int Count { get; }

    public bool IsAll => VendorKey == null;
    public bool IsUnknown => VendorKey == string.Empty;

    public string DisplayName
    {
        get
        {
            string label = IsAll
                ? Services.LanguageService.Instance["Phase1_AllVendors"]
                : IsUnknown
                    ? Services.LanguageService.Instance["Vendor_Unknown"]
                    : VendorKey!;
            return $"{label} ({Count})";
        }
    }

    public VendorFilterOption(string? vendorKey, int count)
    {
        VendorKey = vendorKey;
        Count = count;
    }
}
