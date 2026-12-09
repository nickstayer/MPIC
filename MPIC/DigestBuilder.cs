using System.Net;
using System.Text;

namespace MPIC;

/// <summary>
/// Собирает одно сводное HTML-письмо со списком писем, по которым не нашлось сделки.
/// В строке есть всё, что нужно для поиска письма в почте: время получения,
/// отправитель и тема.
/// </summary>
public static class DigestBuilder
{
    public static (string Subject, string Body) Build(
        IReadOnlyList<(string Mailbox, ProcessedLetterStore.LetterRecord Letter)> letters,
        int maxRows)
    {
        var ordered = letters
            .OrderBy(l => l.Letter.ReceivedUtc)
            .ToList();

        var total = ordered.Count;
        var rowsLimit = maxRows > 0 ? maxRows : total;
        var shown = ordered.Take(rowsLimit).ToList();

        var body = new StringBuilder();
        body.Append("<p>Сделки не были созданы после получения этих писем:</p>");

        foreach (var group in shown.GroupBy(x => x.Mailbox).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            body.Append($"<h3>{WebUtility.HtmlEncode(group.Key)} ({group.Count()})</h3>");
            body.Append("<table border=\"1\" cellpadding=\"4\" cellspacing=\"0\" style=\"border-collapse:collapse\">");
            body.Append("<tr><th align=\"left\">Получено</th><th align=\"left\">Отправитель</th><th align=\"left\">Тема</th></tr>");

            foreach (var (_, letter) in group.OrderBy(x => x.Letter.ReceivedUtc))
            {
                var received = letter.ReceivedUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "неизвестно";
                var sender = string.IsNullOrWhiteSpace(letter.Sender) ? "неизвестен" : letter.Sender;
                var subject = string.IsNullOrWhiteSpace(letter.Subject) ? "(без темы)" : letter.Subject;
                var messageIdNote = string.IsNullOrEmpty(letter.MessageId)
                    ? " <i>(без Message-ID)</i>"
                    : string.Empty;

                body.Append("<tr>");
                body.Append($"<td>{WebUtility.HtmlEncode(received)}</td>");
                body.Append($"<td>{WebUtility.HtmlEncode(sender)}</td>");
                body.Append($"<td>{WebUtility.HtmlEncode(subject)}{messageIdNote}</td>");
                body.Append("</tr>");
            }

            body.Append("</table>");
        }

        if (total > shown.Count)
            body.Append($"<p>…и ещё {total - shown.Count} писем (в отчёт попадают первые {shown.Count}).</p>");

        body.Append($"<p>Всего писем без сделки: {total}.</p>");

        return ($"MPIC: письма без сделки ({total})", body.ToString());
    }
}
