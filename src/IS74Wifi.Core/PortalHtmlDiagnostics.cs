using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace IS74Wifi.Core;

// Diagnostics deliberately emit only fixed labels, counts and a fingerprint.
// Never copy title/text, form values, scripts, cookies or URL queries into logs.
internal static class PortalHtmlDiagnostics
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Uri Origin = new("https://w.is74.ru/");

    internal static bool IsSafeStepOneRedirect(Uri? location) =>
        location is not null && Uri.TryCreate(Origin, location, out var resolved) &&
        (resolved.Scheme == Uri.UriSchemeHttps || resolved.Scheme == Uri.UriSchemeHttp) &&
        resolved.Host == Origin.Host &&
        resolved.IsDefaultPort && string.IsNullOrEmpty(resolved.UserInfo) &&
        resolved.AbsolutePath == "/stepOne" && string.IsNullOrEmpty(resolved.Query) &&
        string.IsNullOrEmpty(resolved.Fragment);

    internal static string LocationKind(Uri? location)
    {
        if (location is null) return "none";
        if (IsSafeStepOneRedirect(location)) return "stepOne";
        if (!Uri.TryCreate(Origin, location, out var resolved)) return "other";
        if (resolved.Host != Origin.Host || !resolved.IsDefaultPort ||
            !string.IsNullOrEmpty(resolved.UserInfo)) return "other-origin";
        return resolved.AbsolutePath switch
        {
            "/" => "root",
            "/stepOne" => "stepOne-other",
            "/stepTwo" => "stepTwo",
            "/stepThree" => "stepThree",
            _ => "other"
        };
    }

    internal static string Summarize(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var summary = $"bodyBytes={bytes.Length} bodySha256={hash}";
        try
        {
            var html = Regex.Replace(body, @"<!--.*?-->|<(script|style)\b[^>]*>.*?</\1\s*>", " ",
                Options | RegexOptions.Singleline, RegexTimeout);
            var visible = WebUtility.HtmlDecode(Regex.Replace(html, @"<[^>]*>", " ", Options, RegexTimeout));
            visible = Regex.Replace(visible, @"\s+", " ", Options, RegexTimeout);
            bool Field(string name) => Regex.IsMatch(html,
                @"\bname\s*=\s*[""']?" + name + @"(?=[""'\s/>])", Options, RegexTimeout);
            bool Has(params string[] words) => words.Any(word => visible.Contains(word, StringComparison.OrdinalIgnoreCase));
            var forms = Regex.Matches(html, @"<form\b", Options, RegexTimeout).Count;
            var title = Regex.IsMatch(html, @"<title\b", Options, RegexTimeout);
            return summary + $" titlePresent={title} forms={forms} phoneField={Field("phone")}" +
                $" pushField={Field("sendPush")} codeField={Field("confirmCode")}" +
                $" captchaMarker={Has("captcha", "капч", "я не робот", "я не являюсь роботом")}" +
                $" limitMarker={Has("слишком много", "превышен лимит", "лимит попыток", "повторите позже", "too many requests", "rate limit")}" +
                $" errorMarker={Has("ошибка", "неверн", "некоррект", "не удалось", "error", "invalid")}" +
                $" blockedMarker={Has("заблокирован", "доступ запрещен", "доступ запрещён", "blocked")}" +
                $" unavailableMarker={Has("недоступен", "недоступна", "попробуйте позже", "временно", "unavailable")}" +
                $" authorizationMarker={Has("авторизац", "введите номер", "подтверждени", "sign in", "login")}";
        }
        catch (RegexMatchTimeoutException)
        {
            return summary + " analysis=timeout";
        }
    }
}
