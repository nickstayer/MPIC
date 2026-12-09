using System.Net;
using System.Text.RegularExpressions;
using MegaplanSync.Core.Models.Deal;

namespace MPIC;

/// <summary>
/// Сделка, подготовленная к сопоставлению: время создания, нормализованные email
/// контрагента и нормализованная «Суть».
/// </summary>
public class DealCandidate
{
    public required Deal Deal { get; init; }
    public DateTime Created { get; init; }
    public HashSet<string> Emails { get; init; } = new(StringComparer.Ordinal);
    public string NormalizedDescription { get; init; } = string.Empty;

    /// <summary>«Суть» сделки, разбитая на слова: сравнение не зависит от пробелов и пунктуации.</summary>
    public string[] DescriptionTokens { get; init; } = [];
}

/// <summary>
/// Правила сопоставления письма со сделкой:
/// 1) по email контрагента (основное правило);
/// 2) резервно — по первым словам тела письма в «Сути» сделки (deal.description).
/// </summary>
public static class DealMatcher
{
    /// <summary>
    /// Минимум слов письма, которые должны подряд встретиться в «Сути». Меньше —
    /// слишком много случайных совпадений («добрый день прошу подготовить»).
    /// </summary>
    private const int MinimumFallbackTokens = 8;

    private static readonly Regex HiddenBlockRegex =
        new(@"<(style|script|head)\b[^>]*>.*?</\1\s*>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex HtmlTagRegex = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    // Невидимые символы, которые не считаются пробельными для \s: «пустые» символы
    // Брайля, разделители нулевой ширины, CGJ. Рассылки набивают ими прехедеры —
    // без нормализации одинаковый текст перестаёт быть одинаковым.
    private static readonly Regex InvisibleRegex =
        new(@"[\u00AD\u034F\u180E\u200B-\u200F\u2060\u2800\uFEFF]", RegexOptions.Compiled);

    private static readonly Regex TokenSeparatorRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    /// <summary>
    /// Нормализация адреса для сравнения: только trim и нижний регистр.
    /// «+теги» не схлопываются, display-name не учитывается.
    /// </summary>
    public static string? NormalizeEmail(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    /// <summary>
    /// Приводит текст к сравнимому виду: выбрасывает содержимое style/script/head
    /// (иначе письмо без текстовой части даёт фрагмент из CSS), затем срезает теги,
    /// декодирует сущности, убирает невидимые символы, схлопывает пробельные
    /// последовательности и опускает регистр. Одинаково применяется и к телу письма,
    /// и к «Сути» сделки.
    /// </summary>
    public static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var withoutHiddenBlocks = HiddenBlockRegex.Replace(value, " ");
        var withoutTags = HtmlTagRegex.Replace(withoutHiddenBlocks, " ");
        var decoded = WebUtility.HtmlDecode(withoutTags);
        var withoutInvisible = InvisibleRegex.Replace(decoded, " ");
        var collapsed = WhitespaceRegex.Replace(withoutInvisible, " ");

        return collapsed.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Разбивает нормализованный текст на слова. Сравнение по словам не ломается
    /// на разнице в пробелах вокруг скобок и знаков: письмо отдаёт
    /// «адрес (mailto:...)», а «Суть» — «адрес ( mailto:... )».
    /// </summary>
    public static string[] Tokenize(string text) =>
        TokenSeparatorRegex.Split(text).Where(token => token.Length > 0).ToArray();

    /// <summary>
    /// Фрагмент тела письма для резервного поиска. Пустая строка означает,
    /// что фолбэк для этого письма не применяется: слишком короткий текст
    /// («Здравствуйте!») даёт ложные совпадения с чужими сделками.
    /// </summary>
    public static string BuildSnippet(string? body, int maxLength, int minLength)
    {
        var normalized = NormalizeText(body);
        if (normalized.Length == 0 || normalized.Length < minLength)
            return string.Empty;

        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }

    public static List<DealCandidate> Prepare(IEnumerable<Deal> deals)
    {
        var result = new List<DealCandidate>();

        foreach (var deal in deals)
        {
            if (deal?.TimeCreated == null)
                continue;

            var emails = new HashSet<string>(StringComparer.Ordinal);
            foreach (var contactInfo in deal.Contractor?.ContactInfo ?? [])
            {
                if (string.IsNullOrWhiteSpace(contactInfo?.Value) || !contactInfo.Value.Contains('@'))
                    continue;

                var normalized = NormalizeEmail(contactInfo.Value);
                if (normalized != null)
                    emails.Add(normalized);
            }

            var normalizedDescription = NormalizeText(deal.Description);

            result.Add(new DealCandidate
            {
                Deal = deal,
                Created = deal.TimeCreated.Value,
                Emails = emails,
                NormalizedDescription = normalizedDescription,
                DescriptionTokens = Tokenize(normalizedDescription)
            });
        }

        return result.OrderBy(c => c.Created).ToList();
    }

    /// <summary>
    /// Ищет сделку для письма: создана в окне [время письма, момент проверки],
    /// ещё не использована другим письмом. Сначала по email, затем по словам «Сути».
    /// <paramref name="maxDelayMinutes"/> &gt; 0 ограничивает окно сверху, чтобы при
    /// реальном сбое интеграции письмо не «украло» сделку следующего письма.
    /// </summary>
    public static (Deal? Deal, bool ByDescription) FindDeal(
        DateTime letterTimeLocal,
        string? sender,
        string snippet,
        IReadOnlyList<DealCandidate> candidates,
        ISet<string> usedDealIds,
        DateTime checkTimeLocal,
        int maxDelayMinutes = 0)
    {
        var windowEndLocal = maxDelayMinutes > 0
            ? Min(letterTimeLocal.AddMinutes(maxDelayMinutes), checkTimeLocal)
            : checkTimeLocal;

        var normalizedSender = NormalizeEmail(sender);

        if (normalizedSender != null)
        {
            foreach (var candidate in candidates)
            {
                if (IsEligible(candidate, letterTimeLocal, windowEndLocal, usedDealIds)
                    && candidate.Emails.Contains(normalizedSender))
                {
                    return (candidate.Deal, false);
                }
            }
        }

        if (snippet.Length > 0)
        {
            var snippetTokens = Tokenize(snippet);

            // Последнее слово фрагмента могло быть обрезано по длине — его не сравниваем.
            var tokensToMatch = snippetTokens.Length - 1;
            if (tokensToMatch >= MinimumFallbackTokens)
            {
                foreach (var candidate in candidates)
                {
                    if (IsEligible(candidate, letterTimeLocal, windowEndLocal, usedDealIds)
                        && ContainsTokenSequence(candidate.DescriptionTokens, snippetTokens, tokensToMatch))
                    {
                        return (candidate.Deal, true);
                    }
                }
            }
        }

        return (null, false);
    }

    private static DateTime Min(DateTime left, DateTime right) => left <= right ? left : right;

    private static bool ContainsTokenSequence(string[] haystack, string[] needle, int count)
    {
        if (count <= 0 || haystack.Length < count)
            return false;

        for (var start = 0; start <= haystack.Length - count; start++)
        {
            var matched = 0;
            while (matched < count
                   && string.Equals(haystack[start + matched], needle[matched], StringComparison.Ordinal))
            {
                matched++;
            }

            if (matched == count)
                return true;
        }

        return false;
    }

    private static bool IsEligible(
        DealCandidate candidate, DateTime letterTimeLocal, DateTime windowEndLocal, ISet<string> usedDealIds)
    {
        return !usedDealIds.Contains(candidate.Deal.Id)
            && candidate.Created >= letterTimeLocal
            && candidate.Created <= windowEndLocal;
    }
}
