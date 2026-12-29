using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using VstDeleter.Models;

namespace VstDeleter.Services;

public static class InstalledPluginsDiscovery
{
    private static readonly HashSet<string> CommonTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "org", "net", "io", "co", "de", "fr", "uk", "nl", "se", "ch", "jp",
        "au", "ca", "it", "es", "pl", "eu", "us", "info", "biz", "audio", "music",
        "sound", "studio", "app", "dev", "me", "tv", "cc", "pro", "ai"
    };

    private static readonly HashSet<string> GenericVendorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "yourcompany", "your company", "mycompany", "my company", "company",
        "unknown", "default", "example", "none", "n/a", "untitled", "vendor",
        "manufacturer", "plugin", "plugins", "vst", "vst3", "audiounit", "clap",
        "aax", "audio", "music", "localhost", "juce", "test", "demo"
    };

    private static readonly Regex LegalSuffixRegex = new(
        @"(?:\s*,\s*|\s+)(?:inc\.?|llc\.?|l\.l\.c\.?|ltd\.?|limited|gmbh|corp\.?|corporation|s\.a\.r\.l\.?|sarl|s\.a\.s\.?|sas|s\.r\.l\.?|srl|s\.a\.|b\.v\.?|bv|a\.g\.?|ag|ab|aps|pty\.?|co\.?|oü|oy|kg|ug|sp\.?\s*z\s*o\.?\s*o\.?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CopyrightYearRegex = new(
        @"\b(?:19|20)\d{2}(?:\s*[-–—]\s*(?:(?:19|20)?\d{2}))?\b",
        RegexOptions.Compiled);

    private static readonly Regex CopyrightPrefixRegex = new(
        @"(?:copyright|\(c\)|©|all\s+rights\s+reserved\.?|https?://\S+|www\.\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static async Task<List<InstalledPlugin>> DiscoverPluginsAsync()
    {
        return await Task.Run(() =>
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // Definiujemy ścieżki: parę (Systemowa, Domowa), przyjazna nazwa formatu oraz fizyczne rozszerzenie.
            var pathsToScan = new List<(string Path, string Format, string Extension)>
            {
                ("/Library/Audio/Plug-Ins/VST", "VST", ".vst"),
                (Path.Combine(home, "Library/Audio/Plug-Ins/VST"), "VST", ".vst"),
                ("/Library/Audio/Plug-Ins/VST3", "VST3", ".vst3"),
                (Path.Combine(home, "Library/Audio/Plug-Ins/VST3"), "VST3", ".vst3"),
                ("/Library/Audio/Plug-Ins/Components", "AudioUnit", ".component"),
                (Path.Combine(home, "Library/Audio/Plug-Ins/Components"), "AudioUnit", ".component"),
                ("/Library/Audio/Plug-Ins/CLAP", "CLAP", ".clap"),
                (Path.Combine(home, "Library/Audio/Plug-Ins/CLAP"), "CLAP", ".clap"),
                ("/Library/Application Support/Avid/Audio/Plug-Ins", "AAX", ".aaxplugin"),
                (Path.Combine(home, "Library/Application Support/Avid/Audio/Plug-Ins"), "AAX", ".aaxplugin")
            };

            var discoveredEntries = new List<(string Name, string Format, string EntryPath)>();

            foreach (var group in pathsToScan)
            {
                if (!Directory.Exists(group.Path))
                    continue;

                try
                {
                    var options = new EnumerationOptions { IgnoreInaccessible = true };
                    foreach (var entry in Directory.EnumerateFileSystemEntries(group.Path, "*", options))
                    {
                        if (entry.EndsWith(group.Extension, StringComparison.OrdinalIgnoreCase))
                        {
                            string name = Path.GetFileNameWithoutExtension(entry);
                            discoveredEntries.Add((name, group.Format, entry));
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"[InstalledPluginsDiscovery Błąd skanowania {group.Path}]: {ex}");
                }
            }

            // Równoległy odczyt metadanych producenta z paczek (moduleinfo.json / Info.plist)
            var bundleVendors = new ConcurrentDictionary<string, (string Vendor, int Score)>(StringComparer.OrdinalIgnoreCase);
            var uniquePaths = discoveredEntries.Select(e => e.EntryPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            Parallel.ForEach(
                uniquePaths,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) },
                entryPath =>
                {
                    try
                    {
                        var detected = ExtractVendorFromBundle(entryPath);
                        if (!string.IsNullOrEmpty(detected.Vendor))
                            bundleVendors[entryPath] = detected;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Log($"[InstalledPluginsDiscovery Błąd metadanych {entryPath}]: {ex.Message}");
                    }
                });

            // Grupowanie wtyczek po nazwie i wybór najlepszego wykrytego producenta spośród formatów
            var pluginFormats = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var pluginBestVendor = new Dictionary<string, (string Vendor, int Score)>(StringComparer.OrdinalIgnoreCase);
            var canonicalObservations = new Dictionary<string, List<(string DisplayName, int Score)>>(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, format, entryPath) in discoveredEntries)
            {
                if (!pluginFormats.TryGetValue(name, out var formats))
                {
                    formats = new HashSet<string>();
                    pluginFormats[name] = formats;
                }
                formats.Add(format);

                if (bundleVendors.TryGetValue(entryPath, out var candidate))
                {
                    string canonical = CanonicalizeVendorKey(candidate.Vendor);
                    if (!string.IsNullOrEmpty(canonical))
                    {
                        if (!canonicalObservations.TryGetValue(canonical, out var obs))
                        {
                            obs = new List<(string, int)>();
                            canonicalObservations[canonical] = obs;
                        }
                        obs.Add(candidate);
                    }

                    if (!pluginBestVendor.TryGetValue(name, out var existing) ||
                        IsBetterVendorCandidate(candidate, existing))
                    {
                        pluginBestVendor[name] = candidate;
                    }
                }
            }

            // Dynamiczne ujednolicenie nazw producentów (np. "Soundtoys, Inc." + "soundtoys" → "Soundtoys")
            var canonicalDisplayNames = BuildCanonicalDisplayNames(canonicalObservations);

            return pluginFormats
                .Select(kvp =>
                {
                    string vendor = string.Empty;
                    if (pluginBestVendor.TryGetValue(kvp.Key, out var best))
                    {
                        string canonical = CanonicalizeVendorKey(best.Vendor);
                        vendor = !string.IsNullOrEmpty(canonical) && canonicalDisplayNames.TryGetValue(canonical, out var unified)
                            ? unified
                            : best.Vendor;
                    }

                    return new InstalledPlugin(
                        kvp.Key,
                        kvp.Value.OrderBy(x => x).ToList(),
                        vendor);
                })
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        });
    }

    private static (string Vendor, int Score) ExtractVendorFromBundle(string bundlePath)
    {
        if (!Directory.Exists(bundlePath))
            return (string.Empty, 0);

        // Priorytet 1: VST3 moduleinfo.json (Factory Info -> Vendor)
        string? moduleInfoVendor = TryReadVst3ModuleInfoVendor(bundlePath);
        if (!string.IsNullOrEmpty(moduleInfoVendor))
            return (moduleInfoVendor, 4);

        // Priorytet 2–4: Contents/Info.plist (AU AudioComponents, CFBundleIdentifier, Copyright)
        string plistPath = Path.Combine(bundlePath, "Contents", "Info.plist");
        if (File.Exists(plistPath))
        {
            var plistVendor = TryReadInfoPlistVendor(plistPath);
            if (!string.IsNullOrEmpty(plistVendor.Vendor))
                return plistVendor;
        }

        return (string.Empty, 0);
    }

    private static string? TryReadVst3ModuleInfoVendor(string bundlePath)
    {
        string[] candidates =
        {
            Path.Combine(bundlePath, "Contents", "Resources", "moduleinfo.json"),
            Path.Combine(bundlePath, "Contents", "moduleinfo.json")
        };

        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;

            try
            {
                string json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json, LenientJsonOptions);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!prop.Name.Equals("Factory Info", StringComparison.OrdinalIgnoreCase) ||
                        prop.Value.ValueKind != JsonValueKind.Object)
                        continue;

                    foreach (var factoryProp in prop.Value.EnumerateObject())
                    {
                        if (factoryProp.Name.Equals("Vendor", StringComparison.OrdinalIgnoreCase) &&
                            factoryProp.Value.ValueKind == JsonValueKind.String)
                        {
                            string? cleaned = CleanVendorDisplayName(factoryProp.Value.GetString());
                            if (!string.IsNullOrEmpty(cleaned))
                                return cleaned;
                        }
                    }
                }
            }
            catch
            {
                // Ignoruj uszkodzony lub niestandardowy moduleinfo.json i przejdź do Info.plist
            }
        }

        return null;
    }

    private static (string Vendor, int Score) TryReadInfoPlistVendor(string plistPath)
    {
        XDocument? doc = LoadPlistDocument(plistPath);
        if (doc?.Root == null)
            return (string.Empty, 0);

        XElement? rootDict = doc.Root.Element("dict");
        if (rootDict == null)
            return (string.Empty, 0);

        // 1. AudioUnit: AudioComponents[].name ("Manufacturer: Plugin Name")
        string? auManufacturerCode = null;
        XElement? audioComponents = TryGetPlistValue(rootDict, "AudioComponents");
        if (audioComponents?.Name.LocalName == "array")
        {
            foreach (var componentDict in audioComponents.Elements("dict"))
            {
                string? auName = TryGetPlistValue(componentDict, "name")?.Value;
                if (!string.IsNullOrWhiteSpace(auName))
                {
                    int colonIdx = auName.IndexOf(':');
                    if (colonIdx > 0)
                    {
                        string? cleaned = CleanVendorDisplayName(auName[..colonIdx]);
                        if (!string.IsNullOrEmpty(cleaned))
                            return (cleaned, 4);
                    }
                }

                if (auManufacturerCode == null)
                {
                    string? code = TryGetPlistValue(componentDict, "manufacturer")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(code) && code.Length == 4 && code.All(c => c >= 33 && c <= 126))
                        auManufacturerCode = code;
                }
            }
        }

        // 2. Uniwersalne dla wszystkich formatów: CFBundleIdentifier (com.arturia.Pigments -> Arturia)
        string? bundleId = TryGetPlistValue(rootDict, "CFBundleIdentifier")?.Value;
        string? bundleIdVendor = ExtractVendorFromBundleId(bundleId);
        if (!string.IsNullOrEmpty(bundleIdVendor))
            return (bundleIdVendor, 3);

        // 3. Fallback: NSHumanReadableCopyright / CFBundleGetInfoString
        string? copyright = TryGetPlistValue(rootDict, "NSHumanReadableCopyright")?.Value
                            ?? TryGetPlistValue(rootDict, "CFBundleGetInfoString")?.Value;
        string? copyrightVendor = ExtractVendorFromCopyright(copyright);
        if (!string.IsNullOrEmpty(copyrightVendor))
            return (copyrightVendor, 2);

        // 4. Ostateczny fallback dla AU: 4-znakowy kod producenta
        if (!string.IsNullOrEmpty(auManufacturerCode))
            return (auManufacturerCode, 1);

        return (string.Empty, 0);
    }

    private static XDocument? LoadPlistDocument(string plistPath)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(plistPath);
            if (bytes.Length == 0) return null;

            string xml;
            bool isBinaryPlist = bytes.Length >= 6 &&
                                 bytes[0] == 'b' && bytes[1] == 'p' && bytes[2] == 'l' &&
                                 bytes[3] == 'i' && bytes[4] == 's' && bytes[5] == 't';

            if (isBinaryPlist)
            {
                xml = ConvertBinaryPlistToXml(plistPath);
                if (string.IsNullOrWhiteSpace(xml)) return null;
            }
            else
            {
                xml = Encoding.UTF8.GetString(bytes);
            }

            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                IgnoreComments = true
            };

            using var stringReader = new StringReader(xml);
            using var xmlReader = XmlReader.Create(stringReader, readerSettings);
            return XDocument.Load(xmlReader);
        }
        catch
        {
            return null;
        }
    }

    private static string ConvertBinaryPlistToXml(string plistPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/plutil",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-convert");
            psi.ArgumentList.Add("xml1");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("-");
            psi.ArgumentList.Add(plistPath);

            using var proc = Process.Start(psi);
            if (proc == null) return string.Empty;

            string output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(true); } catch { }
                return string.Empty;
            }
            return proc.ExitCode == 0 ? output : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static XElement? TryGetPlistValue(XElement dictElement, string keyName)
    {
        XElement? current = dictElement.Elements().FirstOrDefault();
        while (current != null)
        {
            if (current.Name.LocalName == "key")
            {
                XElement? valueElement = current.ElementsAfterSelf().FirstOrDefault();
                if (current.Value.Equals(keyName, StringComparison.OrdinalIgnoreCase))
                    return valueElement;

                current = valueElement?.ElementsAfterSelf().FirstOrDefault();
            }
            else
            {
                current = current.ElementsAfterSelf().FirstOrDefault();
            }
        }

        return null;
    }

    private static string? ExtractVendorFromBundleId(string? bundleId)
    {
        if (string.IsNullOrWhiteSpace(bundleId)) return null;

        string[] parts = bundleId.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return null;

        int vendorIndex;
        if (parts.Length >= 3 &&
            (parts[0].Equals("uk", StringComparison.OrdinalIgnoreCase) ||
             parts[0].Equals("au", StringComparison.OrdinalIgnoreCase) ||
             parts[0].Equals("jp", StringComparison.OrdinalIgnoreCase) ||
             parts[0].Equals("nz", StringComparison.OrdinalIgnoreCase)) &&
            (parts[1].Equals("co", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("com", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("org", StringComparison.OrdinalIgnoreCase)))
        {
            vendorIndex = 2;
        }
        else if (CommonTlds.Contains(parts[0]))
        {
            vendorIndex = 1;
        }
        else
        {
            vendorIndex = 0;
        }

        if (vendorIndex >= parts.Length) return null;

        string rawSegment = parts[vendorIndex];
        if (GenericVendorNames.Contains(rawSegment)) return null;

        string formatted = FormatBundleIdSegment(rawSegment);
        return CleanVendorDisplayName(formatted);
    }

    private static string FormatBundleIdSegment(string segment)
    {
        string spaced = segment.Replace('-', ' ').Replace('_', ' ').Trim();
        if (string.IsNullOrEmpty(spaced)) return string.Empty;

        string[] words = spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            bool allLower = w.All(c => !char.IsLetter(c) || char.IsLower(c));
            if (allLower && w.Length > 0)
            {
                words[i] = char.ToUpperInvariant(w[0]) + w[1..];
            }
        }

        return string.Join(" ", words);
    }

    private static string? ExtractVendorFromCopyright(string? copyright)
    {
        if (string.IsNullOrWhiteSpace(copyright)) return null;

        string cleaned = CopyrightPrefixRegex.Replace(copyright, " ");
        cleaned = CopyrightYearRegex.Replace(cleaned, " ");
        cleaned = cleaned.Replace("by ", " ", StringComparison.OrdinalIgnoreCase);

        int splitIdx = cleaned.IndexOfAny(new[] { '\r', '\n', '|', '/' });
        if (splitIdx > 0)
            cleaned = cleaned[..splitIdx];

        cleaned = cleaned.Trim(' ', ',', '.', ';', ':', '-', '–', '—', '(', ')');
        if (cleaned.Length > 42) return null;

        return CleanVendorDisplayName(cleaned);
    }

    private static string? CleanVendorDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        string s = raw.Trim(' ', '"', '\'', ',', '.', ';', ':', '-', '–', '—');
        s = MultiSpaceRegex.Replace(s, " ");

        for (int i = 0; i < 2; i++)
        {
            string stripped = LegalSuffixRegex.Replace(s, string.Empty).Trim(' ', ',', '.', ';', ':', '-', '–', '—');
            if (stripped.Length < 2 || stripped == s) break;
            s = stripped;
        }

        if (s.Length < 2 || GenericVendorNames.Contains(s))
            return null;

        return s;
    }

    private static string CanonicalizeVendorKey(string vendor)
    {
        var sb = new StringBuilder(vendor.Length);
        foreach (char c in vendor)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static bool IsBetterVendorCandidate((string Vendor, int Score) candidate, (string Vendor, int Score) existing)
    {
        if (candidate.Score != existing.Score)
            return candidate.Score > existing.Score;

        return FormatQualityScore(candidate.Vendor) > FormatQualityScore(existing.Vendor);
    }

    private static int FormatQualityScore(string vendor)
    {
        int score = 0;
        if (vendor.Contains(' ')) score += 2;
        if (vendor.Skip(1).Any(char.IsUpper)) score += 1;
        return score;
    }

    private static Dictionary<string, string> BuildCanonicalDisplayNames(
        Dictionary<string, List<(string DisplayName, int Score)>> observations)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (canonical, list) in observations)
        {
            string best = list
                .GroupBy(x => x.DisplayName, StringComparer.Ordinal)
                .OrderByDescending(g => g.Max(x => x.Score))
                .ThenByDescending(g => FormatQualityScore(g.Key))
                .ThenByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .First()
                .Key;

            result[canonical] = best;
        }

        return result;
    }
}
