using MegaplanSync.Core.Interfaces;
using MegaplanSync.Core.Models;
using MegaplanSync.Core.Models.Contractor;
using MegaplanSync.Core.Models.Deal;

namespace MegaplanSync.Core;

/// <summary>
/// Сервис работы с API Мегаплана. В решении MPIC используется только
/// для получения сделок, обновлённых после заданного времени.
/// </summary>
public class ApiService(ILogger logger, IApiClient apiClient, IApiDataMapper dataMapper)
{
    private readonly IApiClient _apiClient = apiClient;
    private readonly IApiDataMapper _dataMapper = dataMapper;

    public async Task<List<Deal>> GetAndMapDealsUpdatedAfter(DateTime afterDateTime)
    {
        logger.LogDebug($"Получаю из Мегаплана сделки, обновленные после: {afterDateTime}");
        var result = new List<Deal>();
        long lastId = Consts.ID_BEFORE_START_ID;
        var normalizer = new DataNormalizer(Consts.MAPPING_DEAL_RULES_FILE);

        while (true)
        {
            string jsonPayload = DealPayload.GetLastUpdatedDealsPayload(afterId: lastId);
            var json = await _apiClient.GetEntitiesJsonAsync(Consts.ENTITY_NAME_DEAL, jsonPayload);

            // null означает сбой запроса (неуспешный HTTP-статус или ошибку транспорта):
            // пустой список Мегаплан возвращает валидным JSON. Молча вернуть частичный
            // результат нельзя — иначе сбой API выглядит как «сделок нет».
            if (string.IsNullOrEmpty(json))
                throw new HttpRequestException(
                    "API Мегаплана не вернул данные при запросе сделок.");

            var deals = _dataMapper.MapEntities<Deal>(json);
            if (deals == null || deals.Count == 0)
                break;

            foreach (var deal in deals)
            {
                normalizer.Normalize(deal);
            }

            var oldestDeal = deals.Last();

            result.AddRange(deals.Where(d => d.TimeUpdated != null && d.TimeUpdated.Value > afterDateTime));

            if (oldestDeal.TimeUpdated == null || oldestDeal.TimeUpdated.Value <= afterDateTime)
            {
                break;
            }

            lastId = long.Parse(oldestDeal.Id);
            logger.LogInformation($"Ищем после Id: {lastId}");
        }

        // В списочном ответе Мегаплан разворачивает контрагента только у первой сделки:
        // у остальных сделок того же контрагента приходит короткая ссылка без contactInfo,
        // и сопоставление по email ломается. Догружаем карточки контрагентов по id.
        await EnrichContractorsAsync(result);

        logger.LogDebug($"Всего получено сделок: {result.Count}");
        return result;
    }

    /// <summary>
    /// Догружает contactInfo контрагентов, по которым список сделок вернул короткую ссылку.
    /// Ошибку API не глотаем: неполный список контрагентов дал бы ложные выводы
    /// «сделка не создана», как и неполный список сделок.
    /// </summary>
    private async Task EnrichContractorsAsync(List<Deal> deals)
    {
        var contractorIds = deals
            .Where(d => d.Contractor != null
                && !string.IsNullOrWhiteSpace(d.Contractor.Id)
                && (d.Contractor.ContactInfo == null || d.Contractor.ContactInfo.Count == 0))
            .Select(d => d.Contractor!.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (contractorIds.Count == 0)
            return;

        logger.LogInformation(
            $"В выборке {contractorIds.Count} контрагентов без контактных данных — догружаю карточки.");

        var contactInfoById = new Dictionary<string, List<ContactInfo>>(StringComparer.Ordinal);
        var payload = ContractorPayload.GetContactInfoPayload();

        foreach (var contractorId in contractorIds)
        {
            var json = await _apiClient.GetEntityJsonAsync(Consts.ENTITY_NAME_CONTRACTOR, contractorId, payload);
            if (string.IsNullOrEmpty(json))
                throw new HttpRequestException(
                    $"API Мегаплана не вернул контрагента {contractorId}.");

            var contractor = _dataMapper.MapEntity<Contractor>(json);
            if (contractor == null)
                throw new HttpRequestException(
                    $"API Мегаплана вернул некорректные данные контрагента {contractorId}.");

            contactInfoById[contractorId] = contractor.ContactInfo ?? [];
        }

        foreach (var deal in deals)
        {
            if (deal.Contractor != null && contactInfoById.TryGetValue(deal.Contractor.Id, out var contactInfo))
                deal.Contractor.ContactInfo = contactInfo;
        }
    }
}
