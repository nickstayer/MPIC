using System.Net;
using MegaplanSync.ApiClient;
using MegaplanSync.Core;
using MegaplanSync.Core.Interfaces;
using MegaplanSync.Core.Models.Deal;
using MegaplanSync.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MPIC;

/// <summary>
/// Мониторинг интеграции «письмо → сделка»: каждое новое письмо из Входящих должно
/// обзавестись сделкой в Мегаплане. Письма без сделки попадают в сводный отчёт.
/// </summary>
public class MpicWorker : BackgroundService
{
    /// <summary>Сколько циклов подряд пробуем переслать письмо одному адресату.</summary>
    private const int MaxForwardAttemptsPerAddress = 5;

    /// <summary>Сколько писем одного ящика перечитываем и отправляем за один заход.</summary>
    private const int ForwardBatchSize = 5;

    private readonly ILogger<MpicWorker> _logger;
    private readonly RootSettings _settings;

    public MpicWorker(ILogger<MpicWorker> logger, IOptions<RootSettings> settings)
    {
        _logger = logger;
        _settings = settings.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Инициализация службы MPIC");

        MegaplanSync.Core.Interfaces.ILogger logger = Logger.Instance;
        logger.LogInformation("Инициализация");

        var retryDelay = TimeSpan.FromSeconds(Math.Max(1, _settings.RetryDelaySeconds));
        var emailService = new EmailService(_settings.NotificationSettings, logger, _settings.SmtpRetryCount, retryDelay);
        var notificationManager = new NotificationManager(_settings.MonitorErrorThrottleHours);
        var processedLetterStore = new ProcessedLetterStore(retentionDays: _settings.LetterRetentionDays);

        if (!ValidateRecipientSettings(logger, emailService))
            return;

        if (_settings.MonitoredMailboxes.Count == 0)
        {
            await FailFastAsync(logger, emailService,
                "Ошибка: настройки мониторинга не найдены или пусты. Проверьте appsettings.json, user secrets и переменные окружения.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.Username)
            || string.IsNullOrWhiteSpace(_settings.Password)
            || string.IsNullOrWhiteSpace(_settings.BaseApUrl))
        {
            await FailFastAsync(logger, emailService,
                "Ошибка: не заданы настройки доступа к API Мегаплана (Username, Password, BaseApUrl).");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("--- Начало цикла проверки ---");

            try
            {
                await RunCycleAsync(
                    logger, emailService, notificationManager, processedLetterStore,
                    retryDelay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError($"❌Непредвиденная ошибка цикла проверки: {ex.Message}", ex, logToConsole: true);
            }

            logger.LogInformation("--- Конец цикла проверки ---");

            if (_settings.RunIntervalMinutes > 0)
            {
                logger.LogInformation($"Следующий запуск через {_settings.RunIntervalMinutes} мин.");
                try
                {
                    await Task.Delay(_settings.RunIntervalMinutes * 60 * 1000, stoppingToken);
                }
                catch (TaskCanceledException)
                {
                    // Ожидаемое поведение при остановке службы
                    break;
                }
            }
            else
            {
                logger.LogInformation("❌Интервал запуска не настроен или равен 0. Завершение работы.");
                break;
            }
        }

        logger.LogInformation("❌Служба MPIC остановлена.");
    }

    private static async Task FailFastAsync(
        MegaplanSync.Core.Interfaces.ILogger logger, EmailService emailService, string message)
    {
        logger.LogCritical($"❌{message}");

        // Без получателей отчёта отправить уведомление некому — остаётся только лог.
        if (emailService.ReportEmails.Count == 0)
            return;

        await emailService.SendNotificationAsync("Критическая ошибка MPIC", message);
        await emailService.CloseAsync();
    }

    /// <summary>
    /// Проверяет получателей отчёта и пересылки до начала работы. Опечатка в адресе
    /// не должна превращаться в молчаливое отсутствие писем: проверка не запускается,
    /// ошибка видна в файловом логе и журнале событий.
    /// </summary>
    private static bool ValidateRecipientSettings(
        MegaplanSync.Core.Interfaces.ILogger logger, EmailService emailService)
    {
        if (emailService.ReportEmails.Count == 0)
        {
            logger.LogCritical(
                "❌Не заданы получатели отчёта (NotificationSettings:ReportEmails). Проверка не запущена.");
            return false;
        }

        var invalidReport = emailService.ReportEmails
            .Where(address => !EmailAddresses.IsValid(address))
            .ToList();
        if (invalidReport.Count > 0)
        {
            logger.LogCritical(
                $"❌Некорректные адреса в ReportEmails: {string.Join(", ", invalidReport)}. Проверка не запущена.");
            return false;
        }

        var invalidForward = emailService.ForwardEmails
            .Where(address => !EmailAddresses.IsValid(address))
            .ToList();
        if (invalidForward.Count > 0)
        {
            logger.LogCritical(
                $"❌Некорректные адреса в ForwardEmails: {string.Join(", ", invalidForward)}. Проверка не запущена.");
            return false;
        }

        if (emailService.ForwardEmails.Count == 0)
            logger.LogInformation("Пересылка писем без сделки выключена: ForwardEmails пуст.");

        return true;
    }

    private async Task RunCycleAsync(
        MegaplanSync.Core.Interfaces.ILogger logger,
        EmailService emailService,
        NotificationManager notificationManager,
        ProcessedLetterStore store,
        TimeSpan retryDelay,
        CancellationToken stoppingToken)
    {
        try
        {
            // 1. Забираем новые письма по водяному знаку UID.
            foreach (var mailbox in _settings.MonitoredMailboxes)
            {
                if (stoppingToken.IsCancellationRequested)
                    return;

                await ReadMailboxAsync(
                    logger, emailService, notificationManager, store, mailbox, retryDelay, stoppingToken);
            }

            // 2. Выносим вердикты письмам, которым уже пора.
            await EvaluatePendingLettersAsync(
                logger, emailService, notificationManager, store, retryDelay, stoppingToken);

            // 3. Отчёт, затем пересылки писем без сделки — одним SMTP-соединением на цикл.
            await SendReportAndForwardsAsync(logger, emailService, store, retryDelay, stoppingToken);
        }
        finally
        {
            // Соединение не должно жить между циклами: SMTP-сервер закроет его сам.
            await emailService.CloseAsync();
        }
    }

    private async Task ReadMailboxAsync(
        MegaplanSync.Core.Interfaces.ILogger logger,
        EmailService emailService,
        NotificationManager notificationManager,
        ProcessedLetterStore store,
        MailboxSettings mailbox,
        TimeSpan retryDelay,
        CancellationToken stoppingToken)
    {
        var mailboxState = store.GetMailbox(mailbox.Username);
        var reader = new EmailReader(mailbox.Username, mailbox.Password, _settings.Imap);

        ImapReadResult result;
        try
        {
            result = await RetryPolicy.ExecuteAsync(
                ct => reader.GetNewEmailsAsync(mailboxState.LastSeenUid, mailboxState.UidValidity, ct),
                _settings.ImapRetryCount,
                retryDelay,
                logger,
                $"чтение ящика {mailbox.Username}",
                stoppingToken);
        }
        catch (Exception ex)
        {
            // Ящик не прочитан: письма этого ящика в отчёт «без сделки» не попадают,
            // иначе одна сетевая ошибка превращается в сотню ложных строк.
            await SendMonitorErrorAsync(
                logger, emailService, notificationManager, mailbox.Username, "imap",
                $"Не удалось прочитать ящик <b>{WebUtility.HtmlEncode(mailbox.Username)}</b>:<br>" +
                $"{WebUtility.HtmlEncode(ex.Message)}<br>" +
                "Письма этого ящика в текущем цикле не проверялись.");
            return;
        }

        notificationManager.ClearMonitorError(mailbox.Username);

        var added = 0;
        var ignored = 0;

        foreach (var letter in result.Letters)
        {
            if (letter.Sender != null && IsIgnoredSender(letter.Sender))
            {
                ignored++;
                continue;
            }

            if (store.Contains(mailbox.Username, letter.Uid, letter.MessageId))
                continue;

            // Фрагмент тела считаем один раз: на последующих циклах письмо уже не перечитываем.
            var snippet = DealMatcher.BuildSnippet(
                letter.Body,
                _settings.DealDescriptionSnippetLength,
                _settings.DealDescriptionSnippetMinLength);

            store.AddLetter(mailbox.Username, letter, snippet, result.UidValidity);
            added++;
        }

        store.UpdateWatermark(mailbox.Username, result.UidValidity, result.MaxUid);
        store.Save();

        logger.LogInformation(added > 0 || ignored > 0 || result.SkippedForwarded > 0
            ? $"Ящик {mailbox.Username}: новых писем к проверке {added}, проигнорировано {ignored}, " +
              $"пропущено пересланных MPIC {result.SkippedForwarded}."
            : $"Ящик {mailbox.Username}: новых писем нет.");
    }

    private async Task EvaluatePendingLettersAsync(
        MegaplanSync.Core.Interfaces.ILogger logger,
        EmailService emailService,
        NotificationManager notificationManager,
        ProcessedLetterStore store,
        TimeSpan retryDelay,
        CancellationToken stoppingToken)
    {
        // Письмо получает вердикт не раньше, чем ему исполнится MaxTimeToCreateDealAfterLetter:
        // за это время интеграция успевает создать сделку, и мы не поднимаем ложную тревогу.
        var verdictCutoffUtc = DateTime.UtcNow.AddMinutes(-Math.Max(0, _settings.MaxTimeToCreateDealAfterLetter));
        var pending = store.GetPending(verdictCutoffUtc);

        if (pending.Count == 0)
        {
            logger.LogInformation("Писем, готовых к вердикту, нет.");
            return;
        }

        var oldestUtc = pending.Min(p => p.Letter.ReceivedUtc!.Value);
        var afterLocal = oldestUtc.ToLocalTime().AddMinutes(-1);

        List<Deal> deals;
        try
        {
            deals = await RetryPolicy.ExecuteAsync(
                _ => GetDealsUpdatedAfter(logger, _settings, afterLocal),
                _settings.ApiRetryCount,
                retryDelay,
                logger,
                "получение сделок из Мегаплана",
                stoppingToken);
        }
        catch (Exception ex)
        {
            await SendMonitorErrorAsync(
                logger, emailService, notificationManager, "megaplan_api", "api",
                $"Не удалось получить сделки из Мегаплана:<br>{WebUtility.HtmlEncode(ex.Message)}<br>" +
                "Письма остаются в очереди и будут проверены в следующем цикле.");
            return;
        }

        notificationManager.ClearMonitorError("megaplan_api");

        var candidates = DealMatcher.Prepare(deals);
        var usedDealIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkTimeLocal = DateTime.Now;
        var dealsWithDescription = candidates.Count(c => c.NormalizedDescription.Length > 0);

        int found = 0, matchedByDescription = 0, notFound = 0;

        // Старые письма обрабатываем первыми: сделка достаётся тому письму, которое пришло раньше.
        foreach (var (mailboxUsername, letter) in pending.OrderBy(p => p.Letter.ReceivedUtc))
        {
            if (stoppingToken.IsCancellationRequested)
                return;

            var letterTimeLocal = letter.ReceivedUtc!.Value.ToLocalTime();
            var snippet = letter.Snippet ?? string.Empty;

            var (deal, byDescription) = DealMatcher.FindDeal(
                letterTimeLocal, letter.Sender, snippet, candidates, usedDealIds, checkTimeLocal,
                _settings.DealMatchMaxDelayMinutes);

            if (deal != null)
            {
                usedDealIds.Add(deal.Id);
                store.MarkOutcome(mailboxUsername, letter.Uid, ProcessedLetterStore.OutcomeDealFound, deal.Id);
                found++;
                if (byDescription)
                    matchedByDescription++;

                logger.LogInformation(
                    $"✅Ящик {mailboxUsername}: письмо от {letter.Sender} " +
                    $"({letterTimeLocal:dd.MM.yyyy HH:mm}) — сделка {deal.Id}" +
                    (byDescription ? " (по «Сути»)" : string.Empty) + ".");
            }
            else
            {
                store.MarkOutcome(mailboxUsername, letter.Uid, ProcessedLetterStore.OutcomeNoDeal);
                notFound++;

                logger.LogWarning(
                    $"⚠️Ящик {mailboxUsername}: для письма от {letter.Sender} " +
                    $"({letterTimeLocal:dd.MM.yyyy HH:mm}, тема «{letter.Subject}») сделка не найдена.");
            }
        }

        store.Save();

        logger.LogInformation(
            $"Вердикты: сделка найдена {found} (из них по «Сути» {matchedByDescription}), " +
            $"без сделки {notFound}. Сделок в выборке {candidates.Count}, " +
            $"из них с заполненной «Сутью» {dealsWithDescription}.");

        if (notFound > 0 && dealsWithDescription == 0)
        {
            logger.LogWarning(
                "⚠️Ни у одной сделки в выборке нет «Сути»: резервное сопоставление не работает. " +
                "Проверьте, что API отдаёт поле description.");
        }
    }

    /// <summary>
    /// Отправляет сводный отчёт, затем пересылает письма без сделки получателям
    /// ForwardEmails. Отчёт и пересылки независимы: сбой одного не мешает другому.
    /// Оба этапа используют одно SMTP-соединение цикла.
    /// </summary>
    private async Task SendReportAndForwardsAsync(
        MegaplanSync.Core.Interfaces.ILogger logger,
        EmailService emailService,
        ProcessedLetterStore store,
        TimeSpan retryDelay,
        CancellationToken stoppingToken)
    {
        var unreported = store.GetUnreported();
        var forwardingEnabled = emailService.ForwardEmails.Count > 0;

        List<(string Mailbox, ProcessedLetterStore.LetterRecord Letter)> forwardCandidates =
            forwardingEnabled ? store.GetForwardCandidates() : [];

        if (unreported.Count == 0 && forwardCandidates.Count == 0)
            return;

        if (unreported.Count > 0)
            await SendDigestAsync(logger, emailService, store, unreported, forwardingEnabled, stoppingToken);

        if (forwardCandidates.Count > 0)
            await ForwardLettersAsync(logger, emailService, store, forwardCandidates, retryDelay, stoppingToken);
    }

    private async Task SendDigestAsync(
        MegaplanSync.Core.Interfaces.ILogger logger,
        EmailService emailService,
        ProcessedLetterStore store,
        List<(string Mailbox, ProcessedLetterStore.LetterRecord Letter)> unreported,
        bool forwardingEnabled,
        CancellationToken stoppingToken)
    {
        var (subject, body) = DigestBuilder.Build(unreported, _settings.ReportMaxRows);

        if (!await emailService.SendNotificationAsync(subject, body, stoppingToken))
        {
            logger.LogWarning("⚠️Отчёт не отправлен, повторю в следующем цикле.");
            return;
        }

        // При выключенной пересылке письма помечаются как «пересылать не нужно»:
        // включение ForwardEmails позже не приведёт к лавине старых писем.
        store.MarkNotified(
            unreported.Select(u => (u.Mailbox, u.Letter.Uid)),
            forwardingEnabled ? null : "пересылка выключена");
        store.Save();

        logger.LogInformation($"Отчёт отправлен: писем без сделки {unreported.Count}.");
    }

    /// <summary>
    /// Пересылает письма без сделки: на каждый адрес ForwardEmails уходит отдельное
    /// письмо с оригинальным телом и всеми вложениями. Доставка учитывается по адресам,
    /// поэтому повтор после частичного сбоя не дублирует уже доставленные экземпляры.
    /// Письма перечитываются по UID пачками на ящик (одно IMAP-подключение на пачку).
    /// </summary>
    private async Task ForwardLettersAsync(
        MegaplanSync.Core.Interfaces.ILogger logger,
        EmailService emailService,
        ProcessedLetterStore store,
        List<(string Mailbox, ProcessedLetterStore.LetterRecord Letter)> candidates,
        TimeSpan retryDelay,
        CancellationToken stoppingToken)
    {
        var pending = candidates
            .Where(candidate => GetPendingAddresses(emailService, candidate.Letter).Count > 0)
            .ToList();

        if (pending.Count == 0)
            return;

        var mailboxes = _settings.MonitoredMailboxes
            .GroupBy(mailbox => mailbox.Username, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        int forwarded = 0, failed = 0, impossible = 0;

        foreach (var group in pending.GroupBy(candidate => candidate.Mailbox, StringComparer.OrdinalIgnoreCase))
        {
            if (stoppingToken.IsCancellationRequested)
                return;

            if (!mailboxes.TryGetValue(group.Key, out var mailbox))
            {
                impossible += MarkAllGaveUp(
                    logger, store, emailService, group.Key,
                    group.Select(candidate => candidate.Letter).ToList(),
                    "ящик не найден в MonitoredMailboxes");
                continue;
            }

            // Читаем и отправляем небольшими пачками: держать в памяти вложения
            // всех писем ящика одновременно нельзя.
            foreach (var chunk in group.OrderBy(candidate => candidate.Letter.ReceivedUtc).Chunk(ForwardBatchSize))
            {
                if (stoppingToken.IsCancellationRequested)
                    return;

                ImapForwardFetchResult fetched;
                try
                {
                    var reader = new EmailReader(mailbox.Username, mailbox.Password, _settings.Imap);
                    var uids = chunk.Select(candidate => candidate.Letter.Uid).ToList();

                    fetched = await RetryPolicy.ExecuteAsync(
                        ct => reader.GetMessagesByUidsAsync(uids, ForwardBuilder.MaxMessageSizeBytes, ct),
                        _settings.ImapRetryCount,
                        retryDelay,
                        logger,
                        $"перечитывание писем для пересылки ({mailbox.Username})",
                        stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Временный сбой чтения: попытку пересылки не расходуем, письма
                    // остаются в очереди и будут пересланы в следующем цикле.
                    logger.LogWarning(
                        $"⚠️Ящик {group.Key}: не удалось перечитать письма для пересылки " +
                        $"({ex.Message}). Повторю в следующем цикле.");
                    continue;
                }

                foreach (var (mailboxUsername, letter) in chunk)
                {
                    if (stoppingToken.IsCancellationRequested)
                        return;

                    var addresses = GetPendingAddresses(emailService, letter);
                    if (addresses.Count == 0)
                        continue;

                    // Нумерация папки неизвестна или сменилась — под тем же UID может
                    // лежать другое письмо, пересылать его нельзя.
                    if (!letter.UidValidity.HasValue)
                    {
                        impossible += MarkLetterGaveUp(
                            logger, store, mailboxUsername, letter, addresses,
                            "UIDVALIDITY письма неизвестен (прочитано старой версией)");
                        continue;
                    }

                    if (letter.UidValidity.Value != fetched.UidValidity)
                    {
                        impossible += MarkLetterGaveUp(
                            logger, store, mailboxUsername, letter, addresses,
                            "UIDVALIDITY папки изменился, письмо не перечитано");
                        continue;
                    }

                    if (fetched.TooLargeUids.Contains(letter.Uid))
                    {
                        impossible += MarkLetterGaveUp(
                            logger, store, mailboxUsername, letter, addresses,
                            $"письмо больше лимита {ForwardBuilder.MaxMessageSizeBytes / (1024 * 1024)} МБ");
                        continue;
                    }

                    if (!fetched.Messages.TryGetValue(letter.Uid, out var original))
                    {
                        impossible += MarkLetterGaveUp(
                            logger, store, mailboxUsername, letter, addresses,
                            "письмо не найдено в ящике");
                        continue;
                    }

                    if (!string.IsNullOrEmpty(letter.MessageId)
                        && !string.Equals(letter.MessageId, original.MessageId, StringComparison.OrdinalIgnoreCase))
                    {
                        impossible += MarkLetterGaveUp(
                            logger, store, mailboxUsername, letter, addresses,
                            "Message-ID прочитанного письма не совпал с записанным");
                        continue;
                    }

                    try
                    {
                        foreach (var address in addresses)
                        {
                            var forward = ForwardBuilder.Build(
                                original,
                                mailboxUsername,
                                letter.ReceivedUtc ?? DateTime.UtcNow,
                                letter.MessageId,
                                address,
                                _settings.NotificationSettings.SenderEmail);

                            if (await emailService.SendForwardAsync(forward, address, stoppingToken))
                            {
                                store.MarkForwarded(mailboxUsername, letter.Uid, address);
                                forwarded++;

                                logger.LogInformation(
                                    $"✅Ящик {mailboxUsername}: письмо от {letter.Sender} " +
                                    $"({FormatReceived(letter.ReceivedUtc)}, {FormatSubject(letter.Subject)}) переслано на {address}.");
                                continue;
                            }

                            failed++;
                            var attempts = store.RegisterForwardFailure(mailboxUsername, letter.Uid, address);

                            if (attempts >= MaxForwardAttemptsPerAddress)
                            {
                                store.MarkForwardGaveUp(
                                    mailboxUsername, letter.Uid, address,
                                    $"не удалось отправить за {attempts} циклов");

                                logger.LogError(
                                    $"❌Ящик {mailboxUsername}: пересылка письма от {letter.Sender} на {address} " +
                                    $"отменена после {attempts} неудачных попыток.");
                            }
                            else
                            {
                                logger.LogWarning(
                                    $"⚠️Ящик {mailboxUsername}: пересылка письма от {letter.Sender} на {address} " +
                                    $"не удалась (попытка {attempts} из {MaxForwardAttemptsPerAddress}).");
                            }
                        }
                    }
                    finally
                    {
                        // Сохраняем даже при остановке службы: иначе после перезапуска
                        // уже доставленные экземпляры уйдут повторно.
                        store.Save();
                    }
                }
            }
        }

        logger.LogInformation(
            $"Пересылка писем без сделки: отправлено {forwarded}, ошибок {failed}, невозможно {impossible}.");
    }

    /// <summary>
    /// Адреса из ForwardEmails, которым письмо ещё не доставлено и пересылка не отменена.
    /// </summary>
    private static List<string> GetPendingAddresses(
        EmailService emailService, ProcessedLetterStore.LetterRecord letter)
    {
        var pending = new List<string>();

        foreach (var address in emailService.ForwardEmails)
        {
            if (letter.Forwarding != null
                && letter.Forwarding.TryGetValue(address, out var record)
                && (record.ForwardedUtc.HasValue || !string.IsNullOrEmpty(record.GaveUp)))
            {
                continue;
            }

            pending.Add(address);
        }

        return pending;
    }

    private static int MarkLetterGaveUp(
        MegaplanSync.Core.Interfaces.ILogger logger,
        ProcessedLetterStore store,
        string mailboxUsername,
        ProcessedLetterStore.LetterRecord letter,
        List<string> addresses,
        string reason)
    {
        foreach (var address in addresses)
            store.MarkForwardGaveUp(mailboxUsername, letter.Uid, address, reason);

        logger.LogWarning(
            $"⚠️Ящик {mailboxUsername}: письмо от {letter.Sender} " +
            $"({FormatReceived(letter.ReceivedUtc)}, {FormatSubject(letter.Subject)}) не будет переслано: {reason}.");

        return addresses.Count;
    }

    private static int MarkAllGaveUp(
        MegaplanSync.Core.Interfaces.ILogger logger,
        ProcessedLetterStore store,
        EmailService emailService,
        string mailboxUsername,
        List<ProcessedLetterStore.LetterRecord> letters,
        string reason)
    {
        var count = 0;

        foreach (var letter in letters)
            count += MarkLetterGaveUp(
                logger, store, mailboxUsername, letter,
                GetPendingAddresses(emailService, letter), reason);

        return count;
    }

    private static string FormatReceived(DateTime? receivedUtc) =>
        receivedUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "время неизвестно";

    private static string FormatSubject(string? subject) =>
        string.IsNullOrWhiteSpace(subject) ? "(без темы)" : $"«{subject}»";

    private static async Task SendMonitorErrorAsync(
        MegaplanSync.Core.Interfaces.ILogger logger,
        EmailService emailService,
        NotificationManager notificationManager,
        string sourceId,
        string errorType,
        string htmlMessage)
    {
        if (!notificationManager.ShouldSendMonitorError(sourceId, errorType))
        {
            logger.LogWarning(
                $"⚠️Сбой {sourceId} ({errorType}) повторяется, письмо подавлено троттлингом.");
            return;
        }

        if (await emailService.SendNotificationAsync($"Сбой монитора MPIC: {sourceId}", htmlMessage))
            notificationManager.RecordMonitorError(sourceId, errorType);
    }

    /// <summary>
    /// Письмо отправителя из списка исключений: сделки по нему не ждём
    /// (рассылки, роботы, внутренняя почта).
    /// </summary>
    private bool IsIgnoredSender(string sender)
    {
        var normalized = DealMatcher.NormalizeEmail(sender);
        if (normalized == null)
            return false;

        foreach (var ignored in _settings.IgnoredSenders)
        {
            if (DealMatcher.NormalizeEmail(ignored) == normalized)
                return true;
        }

        var atIndex = normalized.LastIndexOf('@');
        if (atIndex < 0)
            return false;

        var domain = normalized[(atIndex + 1)..];

        foreach (var ignoredDomain in _settings.IgnoredDomains)
        {
            var normalizedDomain = ignoredDomain?.Trim().TrimStart('@');
            if (!string.IsNullOrEmpty(normalizedDomain)
                && string.Equals(normalizedDomain, domain, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Сделки, обновлённые после указанного времени. Метод ApiService пагинирует
    /// выборку по timeUpdated и бросает исключение при сбое API.
    /// </summary>
    private static async Task<List<Deal>> GetDealsUpdatedAfter(
        MegaplanSync.Core.Interfaces.ILogger logger,
        RootSettings settings,
        DateTime afterLocal)
    {
        IApiClient apiClient = new MegaApiClient(
            logger: logger,
            tokenFile: Consts.TOKEN_FILE_MEGAPLAN,
            tokenExpAtFile: Consts.TOKEN_EXP_AT_FILE_MEGAPLAN,
            baseApiUrl: settings.BaseApUrl,
            username: settings.Username,
            password: settings.Password);

        IApiDataMapper apiDataMapper = new ApiDataMapper(logger);
        ApiService apiService = new(logger, apiClient, apiDataMapper);

        return await apiService.GetAndMapDealsUpdatedAfter(afterLocal);
    }
}
