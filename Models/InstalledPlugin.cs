using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace VstDeleter.Models;

public partial class InstalledPlugin : ObservableObject
{
    [ObservableProperty] private bool _isSelected;

    public string Name { get; }
    public List<string> Formats { get; }
    public string FormatsSummary => string.Join(", ", Formats);

    public InstalledPlugin(string name, List<string> formats)
    {
        Name = name;
        Formats = formats;
    }
}
