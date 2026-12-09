namespace MegaplanSync.Core.Interfaces;

public interface IApiClient
{
    Task<string?> GetEntitiesJsonAsync(string entityName, string? jsonPayload = null);

    /// <summary>
    /// Чтение одной сущности по id. Нужно для догрузки контрагентов: в списке сделок
    /// Мегаплан отдаёт контактные данные только у первого контрагента, у остальных
    /// сделок того же контрагента приходит короткая ссылка без contactInfo.
    /// </summary>
    Task<string?> GetEntityJsonAsync(string entityName, string id, string? jsonPayload = null);
}
