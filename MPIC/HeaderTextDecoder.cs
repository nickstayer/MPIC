using System.Text;
using MimeKit;

namespace MPIC;

/// <summary>
/// Восстанавливает текст заголовка, который сервер отдал «сырыми» восьмибитными
/// байтами без кодирования RFC 2047.
///
/// По RFC 2047 заголовки должны быть ASCII; письма старых и самописных рассылок
/// кладут кириллицу в <c>Subject</c> как есть. MimeKit такие байты читает как
/// Latin-1 (символ = байт), и тема KOI8-R выглядит как
/// «ëÒÕÇ ÍÅÔÁÌÌÉÞÅÓËÉÊ (ÎÅÌÉË×ÉÄÎÙÊ)» вместо «Круг металлический
/// (неликвидный)». Пересылка сериализует такую тему уже правильным UTF-8,
/// поэтому получатель видит неустранимый мусор.
///
/// Байты заголовка восстанавливаются однозначно (Latin-1), после чего проверяется
/// UTF-8 (он однозначен) и перебираются однобайтовые кириллические кодировки.
/// Кандидат оценивается по тому, насколько он похож на русский текст: регистр
/// слов, смешение письменностей и частотность букв. Этого достаточно, чтобы
/// выбрать между KOI8-R и CP1251 на одних и тех же байтах, но мало, чтобы
/// испортить осмысленный ASCII- или Latin-1-заголовок.
/// </summary>
public static class HeaderTextDecoder
{
    private static readonly Encoding[] Candidates;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>Насколько декодированный текст должен быть «лучше» исходного, чтобы его принять.</summary>
    private const double MinImprovement = 0.5;

    /// <summary>
    /// Бонус кодировке текстовой части письма: тело и заголовок обычно писали
    /// одной кодировкой, и для короткой темы («Привет») этой подсказки хватает,
    /// чтобы не путать KOI8-R с CP1251.
    /// </summary>
    private const double CharsetHintBonus = 3.0;

    /// <summary>
    /// Минимум кириллических букв в результате: одна буква — это, скорее всего,
    /// случайное совпадение с латинским знаком (например, «Ç» → «З»).
    /// </summary>
    private const int MinCyrillicLetters = 2;

    /// <summary>
    /// Частотность букв русского языка (по корпусам, нижний регистр).
    /// Используется как мера «осмысленности» кандидата: в настоящем тексте
    /// преобладают о, е, а, и, н, т, а редкие щ, э, ф выдают моджибейк.
    /// </summary>
    private static readonly Dictionary<char, double> LetterFrequency = new()
    {
        ['о'] = 0.1097, ['е'] = 0.0845, ['а'] = 0.0801, ['и'] = 0.0735, ['н'] = 0.0670,
        ['т'] = 0.0626, ['с'] = 0.0547, ['р'] = 0.0473, ['в'] = 0.0454, ['л'] = 0.0440,
        ['к'] = 0.0349, ['м'] = 0.0321, ['д'] = 0.0298, ['п'] = 0.0281, ['у'] = 0.0262,
        ['я'] = 0.0201, ['ы'] = 0.0190, ['ь'] = 0.0174, ['г'] = 0.0170, ['з'] = 0.0165,
        ['б'] = 0.0159, ['ч'] = 0.0144, ['й'] = 0.0121, ['х'] = 0.0097, ['ж'] = 0.0094,
        ['ш'] = 0.0073, ['ю'] = 0.0064, ['ц'] = 0.0048, ['щ'] = 0.0036, ['э'] = 0.0032,
        ['ф'] = 0.0026, ['ъ'] = 0.0004
    };

    static HeaderTextDecoder()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        Candidates =
        [
            Encoding.GetEncoding("koi8-r"),
            Encoding.GetEncoding(1251),
            Encoding.GetEncoding(866)
        ];
    }

    /// <summary>
    /// Чинит тему или имя отправителя, испорченные чтением восьмибитных байтов
    /// как Latin-1. Значение, уже раскодированное из RFC 2047, возвращается как есть.
    /// </summary>
    /// <param name="value">Текст заголовка из MimeKit.</param>
    /// <param name="charsetHint">Кодировка тела письма (см. <see cref="GetBodyCharset"/>).</param>
    public static string? Repair(string? value, string? charsetHint = null)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        // Настоящий Unicode: значение пришло из RFC 2047 и уже раскодировано,
        // байты из строки не восстановить и чинить нечего.
        foreach (var ch in value)
            if (ch > '\u00FF')
                return value;

        // MimeKit читает байты заголовка как Latin-1, поэтому каждый символ
        // с кодом 0x00..0xFF — это ровно один исходный байт.
        var bytes = Encoding.Latin1.GetBytes(value);
        if (!bytes.Any(b => b >= 0x80))
            return value;

        // UTF-8 проверяется однозначно: если байты образуют корректную
        // последовательность, то это UTF-8 (рассылки нередко кладут его
        // в заголовок «как есть»). Кириллические однобайтовые кодировки такой
        // последовательности не дают: младшие байты у них лежат вне 0x80..0xBF.
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Не UTF-8 — перебираем однобайтовые кодировки ниже.
        }

        var best = value;
        var required = Score(value) + MinImprovement;

        foreach (var encoding in Candidates)
        {
            var candidate = encoding.GetString(bytes);

            if (CountCyrillicLetters(candidate) < MinCyrillicLetters)
                continue;

            var score = Score(candidate);
            if (charsetHint != null && IsSameCharset(charsetHint, encoding))
                score += CharsetHintBonus;

            if (score < required)
                continue;

            best = candidate;
            required = score + MinImprovement;
        }

        return best;
    }

    /// <summary>
    /// Кодировка текстовой части письма. Служит подсказкой при восстановлении
    /// заголовка: чаще всего заголовок и тело письма написаны одной кодировкой.
    /// </summary>
    public static string? GetBodyCharset(MimeMessage message)
    {
        foreach (var part in message.BodyParts)
            if (part is TextPart text && !string.IsNullOrEmpty(text.ContentType.Charset))
                return text.ContentType.Charset;

        return null;
    }

    /// <summary>
    /// Оценка «похожести на настоящий текст». Посимвольно штрафуется мусор
    /// (псевдографика, управляющие символы), затем по словам проверяются регистр,
    /// смешение письменностей и частотность кириллических букв.
    /// </summary>
    private static double Score(string text)
    {
        var score = text.Sum(CharacterScore);
        var index = 0;

        while (index < text.Length)
        {
            if (!char.IsLetter(text[index]))
            {
                index++;
                continue;
            }

            var start = index;
            var cyrillic = 0;
            var latin = 0;
            var seenLower = false;
            var hasInnerUpper = false;
            var frequency = 0.0;

            while (index < text.Length && char.IsLetter(text[index]))
            {
                var ch = text[index++];

                if (IsCyrillic(ch))
                {
                    cyrillic++;
                    frequency += Math.Log10(LetterFrequency.GetValueOrDefault(Normalize(ch), 0.001)) + 1.3;

                    if (char.IsUpper(ch))
                        hasInnerUpper |= seenLower;
                    else
                        seenLower = true;
                }
                else if (IsLatin(ch))
                {
                    latin++;
                }
            }

            if (cyrillic == 0)
                continue;

            score += frequency;

            // Обрывок из одной буквы («О») — не слово: в моджибейке такие
            // осколки возникают из псевдографики, и за них нельзя давать бонус.
            if (index - start >= 2)
                score += 2.0;

            if (latin > 0)
                score -= 6.0; // «Cafй»: в одном слове две письменности — признак моджибейка

            if (hasInnerUpper)
                score -= 4.0; // «лТХЧ»: заглавная внутри слова так не встречается
        }

        return score;
    }

    private static double CharacterScore(char ch)
    {
        if (IsCyrillic(ch))
            return 1.0;

        if (IsLatin(ch))
            return 0.2;

        if (char.IsDigit(ch) || char.IsWhiteSpace(ch))
            return 0.2;

        // Псевдографика DOS (U+2500–U+257F) в теме письма не встречается ни в
        // одном нормальном тексте: она появляется только при неверной кодировке.
        if (ch is >= '\u2500' and <= '\u257F')
            return -3.0;

        if (ch == '\uFFFD' || char.IsControl(ch))
            return -3.0;

        if (char.IsPunctuation(ch) || char.IsSymbol(ch))
            return 0.2;

        // Прочие письменности (греческая, иврит и т.п.): не помогают, но и не мешают.
        if (char.IsLetter(ch))
            return 0.2;

        return -3.0;
    }

    private static int CountCyrillicLetters(string text) => text.Count(IsCyrillic);

    /// <summary>Совпадает ли объявленная кодировка с кандидатом (учитывая псевдонимы вроде cp1251).</summary>
    private static bool IsSameCharset(string charset, Encoding encoding)
    {
        try
        {
            return Encoding.GetEncoding(charset).CodePage == encoding.CodePage;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsCyrillic(char ch) => ch is >= '\u0400' and <= '\u04FF';

    private static bool IsLatin(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '\u00C0' and <= '\u024F');

    /// <summary>«ё» в старых письмах почти всегда пишут как «е», частотность у них общая.</summary>
    private static char Normalize(char ch) => char.ToLowerInvariant(ch) switch
    {
        'ё' => 'е',
        var other => other
    };
}
