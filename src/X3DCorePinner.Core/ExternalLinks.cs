// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;

namespace X3DCorePinner.Core;

/// <summary>
/// The only web addresses the elevated app will hand to the browser. Exact, ordinal match:
/// no prefix matching, no case folding, no trailing-slash variants, so nothing a file, a
/// setting or a crafted link supplies can make the app open another page or another program.
/// </summary>
public static class ExternalLinks
{
    public static bool IsAllowed(string? url) =>
        url is not null &&
        (string.Equals(url, AppInfo.RepoUrl, StringComparison.Ordinal) ||
         string.Equals(url, AppInfo.DonateUrl, StringComparison.Ordinal));
}
