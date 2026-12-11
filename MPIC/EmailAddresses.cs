using MimeKit;

namespace MPIC;

/// <summary>
/// Списки адресов из конфигурации: нормализация и проверка формата.
/// </summary>
public static class EmailAddresses
{
    /// <summary>
    /// Обрезает пробелы, убирает пустые строки и дубли (без учёта регистра).
    /// </summary>
    public static List<string> Normalize(IEnumerable<string?>? source)
    {
        var result = new List<string>();

        foreach (var item in source ?? [])
        {
            var address = item?.Trim();
            if (string.IsNullOrEmpty(address))
                continue;

            if (!result.Contains(address, StringComparer.OrdinalIgnoreCase))
                result.Add(address);
        }

        return result;
    }

    /// <summary>
    /// Адрес разбирается как почтовый. Опечатка в конфиге не должна приводить
    /// к молчаливому отсутствию отчётов или пересылок, поэтому проверяется при старте.
    /// </summary>
    public static bool IsValid(string address) => MailboxAddress.TryParse(address, out _);
}
