using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;

namespace MPIC
{
    /// <summary>
    /// Результат чтения новых писем из ящика.
    /// </summary>
    public class ImapReadResult
    {
        /// <summary>Идентификатор версии UID папки: при его смене нумерация писем начинается заново.</summary>
        public uint UidValidity { get; init; }

        /// <summary>Максимальный UID в папке на момент чтения — новая точка отсчёта.</summary>
        public uint MaxUid { get; init; }

        /// <summary>Письма, пришедшие после последнего обработанного UID.</summary>
        public List<EmailDetails> Letters { get; init; } = [];
    }

    /// <summary>
    /// Читает новые письма из папки ящика по UID-водяному знаку.
    /// Параметры IMAP-подключения берутся из конфигурации (секция MPIC:Imap).
    /// </summary>
    public class EmailReader
    {
        private readonly ImapSettings _imap;
        private readonly string _userName;
        private readonly string _password;

        public EmailReader(string userName, string password, ImapSettings imap)
        {
            _userName = userName;
            _password = password;
            _imap = imap ?? new ImapSettings();
        }

        /// <summary>
        /// Возвращает письма с UID больше <paramref name="lastSeenUid"/>.
        /// Если водяного знака ещё нет (первый запуск) или сменился UIDVALIDITY папки,
        /// список писем пуст, а вызывающая сторона получает новую точку отсчёта:
        /// историю ящика мониторинг не догоняет.
        /// Ошибки не перехватываются — повторы и уведомления делает вызывающая сторона.
        /// </summary>
        public async Task<ImapReadResult> GetNewEmailsAsync(
            uint? lastSeenUid,
            uint? knownUidValidity,
            CancellationToken cancellationToken = default)
        {
            using var client = new ImapClient();

            await client.ConnectAsync(_imap.Host, _imap.Port, _imap.UseSsl, cancellationToken);
            await client.AuthenticateAsync(_userName, _password, cancellationToken);

            var inbox = client.GetFolder(_imap.MailboxName);
            await inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

            uint uidValidity = inbox.UidValidity;
            uint maxUid = inbox.UidNext.HasValue && inbox.UidNext.Value.Id > 0
                ? inbox.UidNext.Value.Id - 1
                : 0;

            // UID могли переиндексировать (перенос ящика, восстановление) — старый
            // водяной знак к новой нумерации не относится, начинаем с текущего максимума.
            bool uidValidityChanged = knownUidValidity.HasValue && knownUidValidity.Value != uidValidity;
            bool seedOnly = lastSeenUid == null || uidValidityChanged;

            if (seedOnly || maxUid <= lastSeenUid!.Value)
            {
                await client.DisconnectAsync(true, cancellationToken);
                return new ImapReadResult { UidValidity = uidValidity, MaxUid = maxUid };
            }

            var range = new UniqueIdRange(new UniqueId(lastSeenUid!.Value + 1), UniqueId.MaxValue);
            var uids = await inbox.SearchAsync(SearchQuery.Uids(range), cancellationToken);

            // Время доставки на сервер (INTERNALDATE) надёжнее заголовка Date: рассылки
            // и пересылки ставят в Date произвольное время, из-за чего письмо «из прошлого»
            // получает вердикт раньше, чем интеграция успевает создать сделку.
            var receivedByUid = new Dictionary<UniqueId, DateTimeOffset>();
            if (uids.Count > 0)
            {
                var summaries = await inbox.FetchAsync(uids, MessageSummaryItems.InternalDate, cancellationToken);
                foreach (var summary in summaries)
                {
                    if (summary.InternalDate.HasValue)
                        receivedByUid[summary.UniqueId] = summary.InternalDate.Value;
                }
            }

            var letters = new List<EmailDetails>(uids.Count);
            foreach (var uid in uids)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Тело нужно для резервного поиска по «Сути» сделки, поэтому читаем письмо целиком.
                var message = await inbox.GetMessageAsync(uid, cancellationToken);

                letters.Add(new EmailDetails
                {
                    Uid = uid.Id,
                    MessageId = message.MessageId,
                    Sender = message.From.Mailboxes.FirstOrDefault()?.Address,
                    Subject = message.Subject,
                    ReceivedDate = receivedByUid.TryGetValue(uid, out var receivedDate)
                        ? receivedDate
                        : message.Date,
                    Body = message.TextBody ?? message.HtmlBody
                });
            }

            await client.DisconnectAsync(true, cancellationToken);
            return new ImapReadResult { UidValidity = uidValidity, MaxUid = maxUid, Letters = letters };
        }
    }
}
