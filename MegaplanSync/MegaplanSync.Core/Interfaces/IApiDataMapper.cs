namespace MegaplanSync.Core.Interfaces;

public interface IApiDataMapper
{
    List<T>? MapEntities<T>(string json);

    /// <summary>
    /// Маппинг одной сущности из ответа API (например, карточки контрагента).
    /// </summary>
    T? MapEntity<T>(string json) where T : class;
}
