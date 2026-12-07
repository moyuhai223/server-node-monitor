using System.Text.RegularExpressions;

namespace SNM.Master.Runtime;

/// <summary>Only known product names and a short release may leave the admin data boundary.</summary>
internal static partial class PublicOsLabel
{
    // Never fall back to the agent string: older agents can send a kernel banner, and Windows includes build/UBR.
    [GeneratedRegex(@"^(?:Microsoft +)?(?<family>Windows Server|Windows|Debian|Ubuntu|Alpine Linux|Alpine|Rocky Linux|AlmaLinux|CentOS Stream|CentOS Linux|CentOS|Red Hat Enterprise Linux|Fedora Linux|Fedora|Arch Linux|openSUSE Leap|openSUSE Tumbleweed|openSUSE|Amazon Linux|Oracle Linux|Linux Mint)(?=$|\s)(?: GNU/Linux)?(?: +(?<release>[0-9]{1,4}(?:\.[0-9]{1,2}){0,2})(?=$|[\s.(\-]))?(?: +(?<edition>Pro|Home|Enterprise|Education|Datacenter|Standard|LTS)(?=$|\s))?(?: +(?<channel>[0-9]{2}H[12])(?=$|\s))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Product();

    internal static (string Label, string Icon) Describe(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", "");
        var match = Product().Match(raw.Trim());
        if (!match.Success) return ("", "");
        var family = match.Groups["family"].Value;
        var label = family;
        var windows = family.StartsWith("Windows", StringComparison.OrdinalIgnoreCase);
        if (match.Groups["release"] is { Success: true } release)
        {
            label += " " + release.Value;
            if (match.Groups["edition"] is { Success: true } edition &&
                (windows || edition.Value.Equals("LTS", StringComparison.OrdinalIgnoreCase))) label += " " + edition.Value;
            if (windows && match.Groups["channel"] is { Success: true } channel) label += " " + channel.Value;
        }
        var icon = family.ToLowerInvariant() switch
        {
            "windows" or "windows server" => "windows", "debian" => "debian", "ubuntu" => "ubuntu",
            "alpine" or "alpine linux" => "alpinelinux", "rocky linux" => "rockylinux", "almalinux" => "almalinux",
            "centos" or "centos linux" or "centos stream" => "centos", "red hat enterprise linux" => "redhat",
            "fedora" or "fedora linux" => "fedora", "arch linux" => "archlinux", "linux mint" => "linuxmint",
            "opensuse" or "opensuse leap" or "opensuse tumbleweed" => "opensuse", _ => "linux",
        };
        return (label, icon);
    }
}
