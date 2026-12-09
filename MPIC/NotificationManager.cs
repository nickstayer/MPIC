using System.Text.Json;
using System.Text.Json.Serialization;

namespace MPIC
{
    /// <summary>
    /// Учёт сбоев самого монитора (чтение IMAP, запрос к API, отправка отчёта).
    /// Нужен, чтобы письмо об ошибке не уходило каждый цикл: не чаще одного раза
    /// в <see cref="_throttle"/> на пару «источник + тип ошибки».
    /// Отчёты о письмах без сделки ведутся в <see cref="ProcessedLetterStore"/>.
    /// </summary>
    public class NotificationManager
    {
        private const string StateFilePath = "notification_state.json";

        private readonly string _filePath;
        private readonly TimeSpan _throttle;
        private readonly object _sync = new();
        private NotificationState _state;

        private class NotificationState
        {
            // Ключ — "источник|тип ошибки"; значение — когда об ошибке уведомляли в последний раз.
            [JsonPropertyName("monitor_errors")]
            public Dictionary<string, DateTime> MonitorErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        public NotificationManager(int throttleHours = 24, string? filePath = null)
        {
            // Состояние живёт рядом с исполняемым файлом, а не в текущей директории службы
            _filePath = filePath ?? Path.Combine(AppContext.BaseDirectory, StateFilePath);
            _throttle = TimeSpan.FromHours(throttleHours > 0 ? throttleHours : 24);
            _state = LoadState();
        }

        public bool ShouldSendMonitorError(string sourceId, string errorType)
        {
            lock (_sync)
            {
                if (!_state.MonitorErrors.TryGetValue(BuildKey(sourceId, errorType), out var lastSentUtc))
                    return true;

                return DateTime.UtcNow - lastSentUtc >= _throttle;
            }
        }

        public void RecordMonitorError(string sourceId, string errorType)
        {
            lock (_sync)
            {
                _state.MonitorErrors[BuildKey(sourceId, errorType)] = DateTime.UtcNow;
                SaveStateLocked();
            }
        }

        /// <summary>
        /// Источник снова работает: снимаем отметки, чтобы следующий сбой уведомил сразу,
        /// а не через сутки.
        /// </summary>
        public void ClearMonitorError(string sourceId)
        {
            lock (_sync)
            {
                var prefix = sourceId + "|";
                var keys = _state.MonitorErrors.Keys
                    .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (keys.Count == 0)
                    return;

                foreach (var key in keys)
                    _state.MonitorErrors.Remove(key);

                SaveStateLocked();
            }
        }

        private static string BuildKey(string sourceId, string errorType) => $"{sourceId}|{errorType}";

        private NotificationState LoadState()
        {
            try
            {
                if (!File.Exists(_filePath))
                    return new NotificationState();

                var json = File.ReadAllText(_filePath);

                // У старого файла была другая схема (BrokenMailboxes/NotifiedErrors).
                // Неизвестные поля игнорируются, поэтому получаем пустое состояние — это ожидаемо.
                var state = JsonSerializer.Deserialize<NotificationState>(json) ?? new NotificationState();

                if (state.MonitorErrors.Comparer != StringComparer.OrdinalIgnoreCase)
                {
                    state.MonitorErrors = new Dictionary<string, DateTime>(
                        state.MonitorErrors, StringComparer.OrdinalIgnoreCase);
                }

                return state;
            }
            catch
            {
                return new NotificationState();
            }
        }

        private void SaveStateLocked()
        {
            try
            {
                var directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);

                var tempPath = _filePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch (Exception ex)
            {
                // Падать нельзя: худшее последствие — ещё одно письмо об ошибке
                Console.WriteLine($"⚠️Не удалось сохранить {StateFilePath}: {ex.Message}");
            }
        }
    }
}
