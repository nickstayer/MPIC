using System.Text.Json;
using System.Text.Json.Serialization;

namespace MPIC;

/// <summary>
/// Файловое хранилище состояния мониторинга: водяной знак UID по каждому ящику
/// и записи о письмах, по которым ещё не вынесен вердикт или по которым уже
/// отправлен отчёт.
/// Выбрано вместо встраиваемой БД (SQLite/LiteDB): объёмы — сотни записей,
/// нет запросов, нужна только устойчивость к сбоям питания и отсутствие зависимостей.
/// </summary>
public class ProcessedLetterStore
{
    private const string StateFilePath = "processed_letters.json";
    private const int CurrentVersion = 2;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly int _retentionDays;
    private readonly object _sync = new();
    private ProcessedLettersState _state;

    public ProcessedLetterStore(string? filePath = null, int retentionDays = 30)
    {
        // Состояние живёт рядом с исполняемым файлом, а не в текущей директории службы
        _filePath = filePath ?? Path.Combine(AppContext.BaseDirectory, StateFilePath);
        _retentionDays = retentionDays > 0 ? retentionDays : 30;
        _state = Load();
    }

    public class ProcessedLettersState
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = CurrentVersion;

        // Ключ — логин ящика.
        [JsonPropertyName("mailboxes")]
        public Dictionary<string, MailboxState> Mailboxes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public class MailboxState
    {
        /// <summary>UIDVALIDITY папки на момент последнего чтения.</summary>
        [JsonPropertyName("uid_validity")]
        public uint? UidValidity { get; set; }

        /// <summary>Наибольший обработанный UID.</summary>
        [JsonPropertyName("last_seen_uid")]
        public uint? LastSeenUid { get; set; }

        [JsonPropertyName("letters")]
        public List<LetterRecord> Letters { get; set; } = [];
    }

    public class LetterRecord
    {
        [JsonPropertyName("uid")]
        public uint Uid { get; set; }

        [JsonPropertyName("message_id")]
        public string? MessageId { get; set; }

        [JsonPropertyName("sender")]
        public string? Sender { get; set; }

        [JsonPropertyName("subject")]
        public string? Subject { get; set; }

        [JsonPropertyName("received_utc")]
        public DateTime? ReceivedUtc { get; set; }

        /// <summary>"deal_found" или "no_deal"; null — вердикт ещё не вынесен.</summary>
        [JsonPropertyName("outcome")]
        public string? Outcome { get; set; }

        [JsonPropertyName("deal_id")]
        public string? DealId { get; set; }

        /// <summary>Когда письмо попало в отчёт (для дедупа).</summary>
        [JsonPropertyName("notified_utc")]
        public DateTime? NotifiedUtc { get; set; }

        /// <summary>
        /// Нормализованный фрагмент тела письма для резервного поиска в «Сути» сделки.
        /// Считается один раз при чтении ящика, чтобы не перечитывать письмо на каждом цикле.
        /// </summary>
        [JsonPropertyName("snippet")]
        public string? Snippet { get; set; }
    }

    public const string OutcomeDealFound = "deal_found";
    public const string OutcomeNoDeal = "no_deal";

    public MailboxState GetMailbox(string mailboxUsername)
    {
        lock (_sync)
        {
            if (!_state.Mailboxes.TryGetValue(mailboxUsername, out var mailbox))
            {
                mailbox = new MailboxState();
                _state.Mailboxes[mailboxUsername] = mailbox;
            }

            return mailbox;
        }
    }

    /// <summary>
    /// Сохраняет новую точку отсчёта по ящику.
    /// </summary>
    public void UpdateWatermark(string mailboxUsername, uint uidValidity, uint lastSeenUid)
    {
        lock (_sync)
        {
            var mailbox = GetMailboxLocked(mailboxUsername);
            bool sameUidValidity = mailbox.UidValidity.HasValue && mailbox.UidValidity.Value == uidValidity;

            mailbox.UidValidity = uidValidity;
            mailbox.LastSeenUid = sameUidValidity && mailbox.LastSeenUid.HasValue
                ? Math.Max(mailbox.LastSeenUid.Value, lastSeenUid)
                : lastSeenUid;
        }
    }

    /// <summary>
    /// Письмо уже встречалось? Сравнение по UID и (при наличии) по Message-ID.
    /// </summary>
    public bool Contains(string mailboxUsername, uint uid, string? messageId)
    {
        lock (_sync)
        {
            var mailbox = GetMailboxLocked(mailboxUsername);
            return mailbox.Letters.Any(l =>
                l.Uid == uid
                || (!string.IsNullOrEmpty(messageId)
                    && !string.IsNullOrEmpty(l.MessageId)
                    && string.Equals(l.MessageId, messageId, StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>
    /// Добавляет письмо в состояние как ожидающее вердикта.
    /// </summary>
    public void AddLetter(string mailboxUsername, EmailDetails letter, string? snippet)
    {
        lock (_sync)
        {
            var mailbox = GetMailboxLocked(mailboxUsername);
            mailbox.Letters.Add(new LetterRecord
            {
                Uid = letter.Uid,
                MessageId = letter.MessageId,
                Sender = letter.Sender,
                Subject = letter.Subject,
                ReceivedUtc = letter.ReceivedDate.ToUniversalTime().UtcDateTime,
                Snippet = snippet
            });
        }
    }

    /// <summary>
    /// Письма без вердикта, полученные не позже <paramref name="receivedBeforeUtc"/>.
    /// </summary>
    public List<(string Mailbox, LetterRecord Letter)> GetPending(DateTime receivedBeforeUtc)
    {
        lock (_sync)
        {
            var result = new List<(string, LetterRecord)>();
            foreach (var (mailboxUsername, mailbox) in _state.Mailboxes)
            {
                foreach (var letter in mailbox.Letters)
                {
                    if (letter.Outcome == null
                        && letter.ReceivedUtc.HasValue
                        && letter.ReceivedUtc.Value <= receivedBeforeUtc)
                    {
                        result.Add((mailboxUsername, letter));
                    }
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Фиксирует вердикт по письму.
    /// </summary>
    public void MarkOutcome(string mailboxUsername, uint uid, string outcome, string? dealId = null)
    {
        lock (_sync)
        {
            var letter = FindLocked(mailboxUsername, uid);
            if (letter == null)
                return;

            letter.Outcome = outcome;
            letter.DealId = dealId;
        }
    }

    /// <summary>
    /// Письма, по которым нет сделки и о которых ещё не отправляли отчёт.
    /// </summary>
    public List<(string Mailbox, LetterRecord Letter)> GetUnreported()
    {
        lock (_sync)
        {
            var result = new List<(string, LetterRecord)>();
            foreach (var (mailboxUsername, mailbox) in _state.Mailboxes)
            {
                foreach (var letter in mailbox.Letters)
                {
                    if (letter.Outcome == OutcomeNoDeal && letter.NotifiedUtc == null)
                        result.Add((mailboxUsername, letter));
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Помечает письма как попавшие в отправленный отчёт.
    /// </summary>
    public void MarkNotified(IEnumerable<(string Mailbox, uint Uid)> letters)
    {
        var now = DateTime.UtcNow;
        lock (_sync)
        {
            foreach (var (mailboxUsername, uid) in letters)
            {
                var letter = FindLocked(mailboxUsername, uid);
                if (letter != null)
                    letter.NotifiedUtc = now;
            }
        }
    }

    public void Save()
    {
        lock (_sync)
        {
            Prune();
            SaveLocked();
        }
    }

    private MailboxState GetMailboxLocked(string mailboxUsername)
    {
        if (!_state.Mailboxes.TryGetValue(mailboxUsername, out var mailbox))
        {
            mailbox = new MailboxState();
            _state.Mailboxes[mailboxUsername] = mailbox;
        }

        return mailbox;
    }

    private LetterRecord? FindLocked(string mailboxUsername, uint uid)
    {
        if (!_state.Mailboxes.TryGetValue(mailboxUsername, out var mailbox))
            return null;

        return mailbox.Letters.FirstOrDefault(l => l.Uid == uid);
    }

    /// <summary>
    /// Удаляет записи с вынесенным вердиктом старше срока хранения.
    /// Письма без вердикта не удаляются, даже если они старые: это признак проблемы.
    /// </summary>
    private void Prune()
    {
        var cutoff = DateTime.UtcNow.AddDays(-_retentionDays);
        foreach (var mailbox in _state.Mailboxes.Values)
        {
            mailbox.Letters.RemoveAll(l =>
                l.Outcome != null
                && l.ReceivedUtc.HasValue
                && l.ReceivedUtc.Value < cutoff);
        }
    }

    private ProcessedLettersState Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return new ProcessedLettersState();

            var json = File.ReadAllText(_filePath);
            var state = JsonSerializer.Deserialize<ProcessedLettersState>(json, SerializerOptions);

            // Файл старого формата (одна запись на ящик) или повреждённый — начинаем с чистого листа.
            if (state == null || state.Version != CurrentVersion)
            {
                Console.WriteLine(
                    $"⚠️{StateFilePath}: формат состояния не совпадает с текущим (v{CurrentVersion}). " +
                    "История писем не переносится, точка отсчёта будет взята из ящика.");
                return new ProcessedLettersState();
            }

            if (state.Mailboxes.Comparer != StringComparer.OrdinalIgnoreCase)
            {
                state.Mailboxes = new Dictionary<string, MailboxState>(
                    state.Mailboxes, StringComparer.OrdinalIgnoreCase);
            }

            return state;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"⚠️Не удалось прочитать {StateFilePath}: {ex.Message}. Состояние будет создано заново.");
            return new ProcessedLettersState();
        }
    }

    /// <summary>
    /// Атомарная запись: сначала во временный файл, затем File.Move.
    /// </summary>
    private void SaveLocked()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            var tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(_state, SerializerOptions));
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            // Падать нельзя: отсутствие файла состояния лишь приведёт к повторной проверке
            Console.WriteLine($"⚠️Не удалось сохранить {StateFilePath}: {ex.Message}");
        }
    }
}
