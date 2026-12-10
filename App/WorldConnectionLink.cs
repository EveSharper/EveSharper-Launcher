namespace EveSharper.Launcher;

internal sealed record WorldConnectionLink(string Address, int Port, bool Tls, string? Pin)
{
    internal static WorldConnectionLink? Parse(string text)
    {
        text = text.Trim();
        if (text.Length > 1024 || text.Any(char.IsWhiteSpace) || text.Contains('\\') ||
            !Uri.TryCreate(text,UriKind.Absolute,out var uri) || uri.Scheme!="evesharper" ||
            uri.UserInfo.Length!=0 || uri.Fragment.Length!=0 || uri.AbsolutePath is not ("" or "/") ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) || uri.Port is <1 or >65535)
            return null;
        bool? tls=null; string? pin=null;
        foreach (var field in uri.Query.TrimStart('?').Split('&'))
        {
            if (tls==null && field is "tls=on" or "tls=off") tls=field=="tls=on";
            else if (pin==null && field.StartsWith("pin=",StringComparison.Ordinal) && field.Length==68 && field[4..].All(Uri.IsHexDigit))
                pin=field[4..].ToUpperInvariant();
            else return null;
        }
        return tls.HasValue && (tls.Value || pin==null) ? new(uri.IdnHost.Trim('[',']'),uri.Port,tls.Value,pin) : null;
    }
}
