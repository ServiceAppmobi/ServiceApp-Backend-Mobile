using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface IClientOrderRepository
{
    List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode, bool accepted);
    BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request);
    BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request);
    BaseOperationResult CloseOrder(Guid contactId, Guid orderId);
    BaseOperationResult DeletePendingOrder(Guid contactId, Guid orderId);
}

public interface IServiceRepository
{
    Guid RegisterServiceRequest(Guid contactId, RegisterServiceModel request);
    Guid RegisterPromotionRequest(Guid contactId, Guid notificationId, RegisterServiceModel request);
    OrderSummaryModel GetServiceRequest(Guid orderId);
    ServiceProviderSummaryModel GetServiceProvider(Guid providerId);
    List<OrderSummaryModel> GetServiceProviderOpinions(Guid providerId);
    List<ServiceProviderSummaryModel> GetServiceProviders(Guid contactId, GetCompaniesModel request);
    List<ServiceGroupModel> GetServicesGroups(CultureInfo culture);
    List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture);
}

public interface IProviderOrderRepository
{
    List<OrderSummaryModel> GetProviderOrders(Guid accountId, int statusCode);
    List<OrderSummaryModel> GetPendingProviderOrders(Guid accountId);
    OrderSummaryModel GetOrderDetails(Guid orderId);
    BaseOperationResult AcceptOrder(Guid accountId, Guid orderId);
    BaseOperationResult RejectOrder(Guid accountId, Guid orderId);
    BaseOperationResult MarkOrderAsPaid(Guid orderId);
    OrderAcceptCostModel GetOrderAcceptCost(Guid accountId);
}

public class ClientOrderRepository : IClientOrderRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public ClientOrderRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode, bool accepted)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression(LogicalOperator.And),
            TopCount = 100
        };
        query.Criteria.AddCondition("new_uslugazleconaprzez", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("statuscode", ConditionOperator.Equal, statusCode);

        // Preserve the legacy mobile contract: an accepted customer order has
        // a provider and confirmation=true; a pending order has confirmation=false
        // and either no provider or an in-progress payment attempt.
        if (accepted)
        {
            query.Criteria.AddCondition("new_firmaprzyjmujacazlecenie", ConditionOperator.NotNull);
            query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true);
        }
        else
        {
            query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, false);
            var assignment = query.Criteria.AddFilter(LogicalOperator.Or);
            assignment.AddCondition("new_firmaprzyjmujacazlecenie", ConditionOperator.Null);
            assignment.AddCondition("new_rozpoczeta_platnosc", ConditionOperator.Equal, true);
        }

        query.AddOrder("createdon", OrderType.Descending);
        return HydrateOrderDetails(service, service.RetrieveMultiple(query).Entities);
    }

    internal static List<OrderSummaryModel> HydrateOrderDetails(IOrganizationService service, IEnumerable<Entity> entities, Guid? paymentContactId = null)
    {
        var rows = entities?.ToList() ?? new List<Entity>();
        if (rows.Count == 0) return new List<OrderSummaryModel>();

        var orders = rows.Select(MapOrder).ToList();
        var contactIds = rows.Select(x => x.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id)
            .Where(x => x.HasValue).Select(x => x.Value).Distinct().ToArray();
        if (contactIds.Length > 0)
        {
            var contacts = new QueryExpression("contact")
            {
                ColumnSet = new ColumnSet("contactid", "firstname", "lastname", "mobilephone", "new_latgeo", "new_lnggeo", "new_oplatazaprzyjeciezlecenia"),
                Criteria = new FilterExpression()
            };
            contacts.Criteria.AddCondition("contactid", ConditionOperator.In, contactIds.Cast<object>().ToArray());
            var byId = service.RetrieveMultiple(contacts).Entities.ToDictionary(x => x.Id);
            for (var i = 0; i < rows.Count; i++)
            {
                var clientId = rows[i].GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id;
                if (!clientId.HasValue || !byId.TryGetValue(clientId.Value, out var client)) continue;
                orders[i].name = client.GetAttributeValue<string>("firstname");
                orders[i].lastname = client.GetAttributeValue<string>("lastname");
                orders[i].phone = client.GetAttributeValue<string>("mobilephone");
                orders[i].lat = ReadNumber(client, "new_latgeo");
                orders[i].lng = ReadNumber(client, "new_lnggeo");
            }


        }

        // Legacy provider pending responses calculate the acceptance fee
        // from the provider contact's fee switch and each order's country flag.
        if (paymentContactId.HasValue)
        {
            var feeContact = service.Retrieve("contact", paymentContactId.Value,
                new ColumnSet("new_oplatazaprzyjeciezlecenia", "new_latgeo", "new_lnggeo"));
            var providerLatitude = ReadNumber(feeContact, "new_latgeo");
            var providerLongitude = ReadNumber(feeContact, "new_lnggeo");
            if (providerLatitude.HasValue && providerLongitude.HasValue)
            {
                foreach (var order in orders)
                {
                    if (order.lat.HasValue && order.lng.HasValue)
                    {
                        var distance = DistanceKm(providerLatitude.Value, providerLongitude.Value, order.lat.Value, order.lng.Value);
                        order.distanceToCustomer = distance.ToString("0.#", CultureInfo.InvariantCulture) + " km";
                    }
                }
            }

            var paymentRequired = feeContact.GetAttributeValue<bool?>("new_oplatazaprzyjeciezlecenia") == true;
            if (paymentRequired)
            {
                var countryIds = rows.Select(x => x.GetAttributeValue<EntityReference>("new_panstwo")?.Id)
                    .Where(x => x.HasValue).Select(x => x.Value).Distinct().ToArray();
                var countriesWithFee = new HashSet<Guid>();
                if (countryIds.Length > 0)
                {
                    var countryQuery = new QueryExpression("new_panstwo")
                    {
                        ColumnSet = new ColumnSet("new_servicefee"),
                        Criteria = new FilterExpression()
                    };
                    countryQuery.Criteria.AddCondition("new_panstwoid", ConditionOperator.In, countryIds.Cast<object>().ToArray());
                    foreach (var country in service.RetrieveMultiple(countryQuery).Entities)
                        if (country.GetAttributeValue<bool?>("new_servicefee") == true)
                            countriesWithFee.Add(country.Id);
                }
                for (var i = 0; i < rows.Count; i++)
                {
                    var countryId = rows[i].GetAttributeValue<EntityReference>("new_panstwo")?.Id;
                    orders[i].isPaymentRequired = countryId.HasValue && countriesWithFee.Contains(countryId.Value);
                }
            }
        }

        var orderIds = rows.Select(x => x.Id).Distinct().ToArray();
        if (orderIds.Length > 0)
        {
            // Customer opinions are stored as related new_opiniaklienta
            // records, with the written text in their CRM annotations.
            var opinionsQuery = new QueryExpression("new_opiniaklienta")
            {
                ColumnSet = new ColumnSet("new_opiniaklientaid", "new_zlecenieuslugi", "new_poziomzadowolenia"),
                Criteria = new FilterExpression()
            };
            opinionsQuery.Criteria.AddCondition("new_zlecenieuslugi", ConditionOperator.In, orderIds.Cast<object>().ToArray());
            var opinions = service.RetrieveMultiple(opinionsQuery).Entities;
            var opinionIds = new List<Guid>();
            foreach (var opinion in opinions)
            {
                var relatedOrderId = opinion.GetAttributeValue<EntityReference>("new_zlecenieuslugi")?.Id;
                var index = relatedOrderId.HasValue ? rows.FindIndex(x => x.Id == relatedOrderId.Value) : -1;
                if (index < 0) continue;
                orders[index].rating = FromCrmRating(opinion.GetAttributeValue<OptionSetValue>("new_poziomzadowolenia"));
                opinionIds.Add(opinion.Id);
            }
            if (opinionIds.Count > 0)
            {
                var opinionNotes = new QueryExpression("annotation")
                {
                    ColumnSet = new ColumnSet("objectid", "notetext"),
                    Criteria = new FilterExpression()
                };
                opinionNotes.Criteria.AddCondition("objectid", ConditionOperator.In, opinionIds.Cast<object>().ToArray());
                foreach (var note in service.RetrieveMultiple(opinionNotes).Entities)
                {
                    var opinionId = note.GetAttributeValue<EntityReference>("objectid")?.Id;
                    var opinion = opinions.FirstOrDefault(x => x.Id == opinionId);
                    var relatedOrderId = opinion?.GetAttributeValue<EntityReference>("new_zlecenieuslugi")?.Id;
                    var index = relatedOrderId.HasValue ? rows.FindIndex(x => x.Id == relatedOrderId.Value) : -1;
                    if (index >= 0) orders[index].opinion = note.GetAttributeValue<string>("notetext");
                }
            }

            var notes = new QueryExpression("annotation")
            {
                ColumnSet = new ColumnSet("objectid", "notetext", "subject"),
                Criteria = new FilterExpression()
            };
            notes.Criteria.AddCondition("objectid", ConditionOperator.In, orderIds.Cast<object>().ToArray());
            notes.Criteria.AddCondition("subject", ConditionOperator.Equal, "Opis problemu");
            foreach (var note in service.RetrieveMultiple(notes).Entities)
            {
                var orderId = note.GetAttributeValue<EntityReference>("objectid")?.Id;
                var index = orderId.HasValue ? rows.FindIndex(x => x.Id == orderId.Value) : -1;
                if (index >= 0 && string.IsNullOrWhiteSpace(orders[index].issueDescription))
                    orders[index].issueDescription = note.GetAttributeValue<string>("notetext");
            }
        }
        return orders;
    }

    private static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double earthRadiusKm = 6371.0088;
        var dLat = (latitude2 - latitude1) * Math.PI / 180d;
        var dLng = (longitude2 - longitude1) * Math.PI / 180d;
        var a = Math.Pow(Math.Sin(dLat / 2d), 2d)
            + Math.Cos(latitude1 * Math.PI / 180d) * Math.Cos(latitude2 * Math.PI / 180d)
            * Math.Pow(Math.Sin(dLng / 2d), 2d);
        return earthRadiusKm * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
    }

    private static double? ReadNumber(Entity entity, string field)
    {
        if (!entity.Attributes.TryGetValue(field, out var raw) || raw == null) return null;
        if (raw is double d) return d;
        if (raw is decimal m) return (double)m;
        return double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    public BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var existing = service.Retrieve("new_zlecenieuslugi", request.OrderId,
            new ColumnSet("new_uslugazleconaprzez", "statuscode", "new_potwierdzenieprzyjeciazlecenia"));
        if (existing.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId ||
            existing.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1 ||
            existing.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true)
            return new BaseOperationResult(false, new ErrorMessage { Code = "039", Message = "Order is not available for re-request." });

        var entity = new Entity("new_zlecenieuslugi", request.OrderId);
        if (request.RealizationDate.HasValue) entity["new_datarozpoczeciazlecenia"] = request.RealizationDate.Value;
        if (request.EndDateTime.HasValue) entity["new_datazakonczeniazlecenia"] = request.EndDateTime.Value;
        service.Update(entity);

        if (!string.IsNullOrWhiteSpace(request.Description))
        {
            var noteQuery = new QueryExpression("annotation")
            {
                ColumnSet = new ColumnSet("annotationid"),
                TopCount = 1,
                Criteria = new FilterExpression(LogicalOperator.And)
            };
            noteQuery.Criteria.AddCondition("objectid", ConditionOperator.Equal, request.OrderId);
            noteQuery.Criteria.AddCondition("subject", ConditionOperator.Equal, "Opis problemu");
            var note = service.RetrieveMultiple(noteQuery).Entities.FirstOrDefault();
            if (note == null)
            {
                note = new Entity("annotation")
                {
                    ["objectid"] = new EntityReference("new_zlecenieuslugi", request.OrderId),
                    ["subject"] = "Opis problemu"
                };
            }
            note["notetext"] = request.Description;
            if (note.Id == Guid.Empty) service.Create(note); else service.Update(note);
        }
        return new BaseOperationResult(true);
    }

    public BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var order = service.Retrieve("new_zlecenieuslugi", request.OrderId,
            new ColumnSet("statuscode", "new_uslugazleconaprzez", "new_firmaprzyjmujacazlecenie"));
        if (order.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId ||
            order.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 100000000)
            return new BaseOperationResult(false);

        var existingQuery = new QueryExpression("new_opiniaklienta")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression()
        };
        existingQuery.Criteria.AddCondition("new_zlecenieuslugi", ConditionOperator.Equal, request.OrderId);
        if (service.RetrieveMultiple(existingQuery).Entities.Any())
            return new BaseOperationResult(false);

        var client = order.GetAttributeValue<EntityReference>("new_uslugazleconaprzez");
        var provider = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        var opinion = new Entity("new_opiniaklienta")
        {
            ["new_zlecenieuslugi"] = new EntityReference("new_zlecenieuslugi", request.OrderId),
            ["new_poziomzadowolenia"] = ToCrmRating(request.Rating),
            ["new_kontakt"] = client,
            ["new_firma"] = provider,
            ["new_name"] = client?.Name ?? string.Empty
        };
        var opinionId = service.Create(opinion);
        if (!string.IsNullOrWhiteSpace(request.Opinion))
        {
            var note = new Entity("annotation")
            {
                ["objectid"] = new EntityReference("new_opiniaklienta", opinionId),
                ["subject"] = "Opinia klienta",
                ["notetext"] = request.Opinion
            };
            service.Create(note);
        }
        return new BaseOperationResult(true);
    }

    public BaseOperationResult CloseOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var existing = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_uslugazleconaprzez", "statuscode", "new_potwierdzenieprzyjeciazlecenia"));
        if (existing.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId ||
            existing.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1 ||
            existing.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") != true)
            return new BaseOperationResult(false, new ErrorMessage { Code = "039", Message = "Order is not available for this operation." });
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["statuscode"] = new OptionSetValue(100000000) // Closed
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult DeletePendingOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var existing = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_uslugazleconaprzez", "statuscode", "new_potwierdzenieprzyjeciazlecenia"));
        if (existing.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId ||
            existing.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1 ||
            existing.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true)
            return new BaseOperationResult(false, new ErrorMessage { Code = "039", Message = "Order is not available for this operation." });
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["statuscode"] = new OptionSetValue(100000001) // Deleted
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    internal static OrderSummaryModel MapOrder(Entity e)
    {
        var serviceRef = e.GetAttributeValue<EntityReference>("new_rodzajuslugi");
        var providerRef = e.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        var countryRef = e.GetAttributeValue<EntityReference>("new_panstwo");
        var startDt = e.GetAttributeValue<DateTime?>("new_datarozpoczeciazlecenia");
        var endDt = e.GetAttributeValue<DateTime?>("new_datazakonczeniazlecenia");
        var closedDt = e.GetAttributeValue<DateTime?>("new_datazamknieciazlecenia");
        var street = ReadTextOrLookupName(e, "new_ulica");
        var number = ReadTextOrLookupName(e, "new_numer");
        var city = ReadTextOrLookupName(e, "new_miejscowosc");
        var postal = ReadTextOrLookupName(e, "new_kodpocztowy");

        return new OrderSummaryModel
        {
            id = e.Id,
            serviceId = serviceRef?.Id.ToString(),
            serviceName = serviceRef?.Name ?? e.GetAttributeValue<string>("new_name"),
            serviceProvider = providerRef?.Name,
            startDateTime = startDt?.ToString("yyyy-MM-dd HH:mm"),
            endDateTime = endDt?.ToString("yyyy-MM-dd HH:mm"),
            closedDateTime = closedDt?.ToString("yyyy-MM-dd HH:mm"),
            street = street,
            number = number,
            postalCode = postal,
            city = city,
            country = countryRef?.Name,
            countryId = countryRef?.Id.ToString(),
            Subject = e.GetAttributeValue<string>("new_name"),
            Address = $"{street} {number}, {city}".Trim(' ', ','),
            CreatedOn = e.GetAttributeValue<DateTime?>("createdon"),
            RealizationDate = startDt,
            StatusCode = e.GetAttributeValue<OptionSetValue>("statuscode")?.Value,
            rating = FromCrmRating(e.GetAttributeValue<OptionSetValue>("new_zadowoleniezuslugi")),
            Description = e.GetAttributeValue<string>("new_opis"),
            paymentStarted = e.GetAttributeValue<bool?>("new_rozpoczeta_platnosc") == true,
            IsPaid = e.GetAttributeValue<bool?>("new_oplacone") == true
        };
    }

    private static string ReadTextOrLookupName(Entity entity, string field)
    {
        if (!entity.Attributes.TryGetValue(field, out var raw) || raw == null) return null;
        if (raw is string text) return text;
        if (raw is EntityReference reference) return reference.Name;
        return Convert.ToString(raw, CultureInfo.InvariantCulture);
    }

    private static int FromCrmRating(OptionSetValue val) => val?.Value switch
    {
        100000005 => 0,
        100000000 => 1,
        100000001 => 2,
        100000002 => 3,
        100000003 => 4,
        100000004 => 5,
        _ => -1
    };

    private static OptionSetValue ToCrmRating(int rating) => rating switch
    {
        0 => new OptionSetValue(100000005),
        1 => new OptionSetValue(100000000),
        2 => new OptionSetValue(100000001),
        3 => new OptionSetValue(100000002),
        4 => new OptionSetValue(100000003),
        5 => new OptionSetValue(100000004),
        _ => null
    };
}

public class ServiceRepository : IServiceRepository
{
    private readonly ICrmClientFactory _crmFactory;
    private readonly IConfiguration _configuration;

    public ServiceRepository(ICrmClientFactory crmFactory, IConfiguration configuration)
    {
        _crmFactory = crmFactory;
        _configuration = configuration;
    }

    public Guid RegisterServiceRequest(Guid contactId, RegisterServiceModel request) =>
        RegisterServiceRequestCore(contactId, request, null);

    public Guid RegisterPromotionRequest(Guid contactId, Guid notificationId, RegisterServiceModel request) =>
        RegisterServiceRequestCore(contactId, request, notificationId);

    private Guid RegisterServiceRequestCore(Guid contactId, RegisterServiceModel request, Guid? promotionNotificationId)
    {
        if (request == null || request.ServiceTypeId == Guid.Empty)
            throw new ArgumentException("A valid serviceId is required.", nameof(request));

        var service = _crmFactory.CreateOrganizationService();
        Guid? promotionAccountId = null;
        if (promotionNotificationId.HasValue)
        {
            // The notification ID is a deterministic idempotency key scoped to
            // this recipient. A repeated tap returns the original order.
            var existing = new QueryExpression("new_zlecenieuslugi")
            {
                ColumnSet = new ColumnSet("new_uslugazleconaprzez"),
                TopCount = 1
            };
            existing.Criteria.AddCondition("new_zlecenieuslugiid", ConditionOperator.Equal, promotionNotificationId.Value);
            var prior = service.RetrieveMultiple(existing).Entities.FirstOrDefault();
            if (prior != null)
            {
                if (prior.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId)
                    throw new InvalidOperationException("Promotion order does not belong to this client.");
                return prior.Id;
            }
            if (request.ProviderIds == null || request.ProviderIds.Count != 1)
                throw new ArgumentException("A single promoted provider is required.");
            promotionAccountId = ResolveAccountOrPrimaryContact(service, request.ProviderIds[0]);
            if (!promotionAccountId.HasValue || !ProviderOffersService(service, promotionAccountId.Value, request.ServiceTypeId))
                throw new ArgumentException("The promoted service is no longer available.");
        }
        var subject = service.Retrieve("subject", request.ServiceTypeId, new ColumnSet("title"));
        var subjectName = subject.GetAttributeValue<string>("title") ?? string.Empty;

        var streetName = request.Street;
        Guid? cityId = null;
        Guid? postalCodeId = null;
        Guid? countryId = Guid.TryParse(request.CountryId, out var parsedCountry) ? parsedCountry : null;
        var latitude = request.Latitude;
        var longitude = request.Longitude;

        // Match the legacy saved-address behaviour: the contact stores its
        // street as new_adres, while orders store a new_ulica lookup.
        if (string.Equals(request.PlaceType, "100000001", StringComparison.Ordinal))
        {
            var contact = service.Retrieve("contact", contactId,
                new ColumnSet("new_ulica", "new_miejscowosc", "new_kodpocztowy", "new_kraj", "new_latgeo", "new_lnggeo", "address1_line2"));
            if (promotionNotificationId.HasValue)
                request.Number = contact.GetAttributeValue<string>("address1_line2") ?? request.Number;
            var savedStreet = contact.GetAttributeValue<EntityReference>("new_ulica");
            streetName = ResolveLookupName(service, savedStreet);
            cityId = contact.GetAttributeValue<EntityReference>("new_miejscowosc")?.Id;
            postalCodeId = contact.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Id;
            countryId = contact.GetAttributeValue<EntityReference>("new_kraj")?.Id ?? countryId;
            latitude = ReadCoordinate(contact, "new_latgeo") ?? latitude;
            longitude = ReadCoordinate(contact, "new_lnggeo") ?? longitude;
        }
        else
        {
            cityId = GetOrCreateLookupId(service, "new_miejscowosc", request.City);
            postalCodeId = GetOrCreateLookupId(service, "new_kodpocztowy", request.PostalCode);
        }

        var streetId = GetOrCreateLookupId(service, "new_ulica", streetName);
        if ((!latitude.HasValue || !longitude.HasValue)
            && !string.IsNullOrWhiteSpace(request.Street)
            && !string.IsNullOrWhiteSpace(request.City))
        {
            var coordinates = ResolveAddressCoordinates(new GetCompaniesModel
            {
                Street = request.Street,
                Number = request.Number,
                PostalCode = request.PostalCode,
                City = request.City
            });
            if (coordinates.HasValue)
            {
                latitude = coordinates.Value.Latitude;
                longitude = coordinates.Value.Longitude;
            }
        }

        var order = new Entity("new_zlecenieuslugi")
        {
            ["new_rodzajuslugi"] = new EntityReference("subject", request.ServiceTypeId),
            ["new_name"] = subjectName,
            ["new_uslugazleconaprzez"] = new EntityReference("contact", contactId),
            ["new_usugaprzyjetaprzez"] = new EntityReference("contact", contactId),
            ["statuscode"] = new OptionSetValue(1),
            ["new_potwierdzenieprzyjeciazlecenia"] = false
        };
        if (streetId.HasValue) order["new_ulica"] = new EntityReference("new_ulica", streetId.Value);
        if (cityId.HasValue) order["new_miejscowosc"] = new EntityReference("new_miejscowosc", cityId.Value);
        if (postalCodeId.HasValue) order["new_kodpocztowy"] = new EntityReference("new_kodpocztowy", postalCodeId.Value);
        if (countryId.HasValue) order["new_panstwo"] = new EntityReference("new_panstwo", countryId.Value);
        if (!string.IsNullOrWhiteSpace(request.Number)) order["new_numer"] = request.Number;
        if (latitude.HasValue) order["new_latgeo"] = latitude.Value.ToString(CultureInfo.InvariantCulture);
        if (longitude.HasValue) order["new_lnggeo"] = longitude.Value.ToString(CultureInfo.InvariantCulture);
        if (int.TryParse(request.PlaceType, out var placeType))
            order["new_typlokalicacji"] = new OptionSetValue(placeType);
        if (DateTime.TryParse(request.StartDateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var start))
            order["new_datarozpoczeciazlecenia"] = start;
        else if (request.RealizationDate.HasValue)
            order["new_datarozpoczeciazlecenia"] = request.RealizationDate.Value;
        if (DateTime.TryParse(request.EndDateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var end))
            order["new_datazakonczeniazlecenia"] = end;

        if (promotionNotificationId.HasValue)
        {
            // Create the order and its provider assignment atomically. No
            // successful response is possible without a visible provider request.
            order.Id = promotionNotificationId.Value;
            var requests = new OrganizationRequestCollection
            {
                new CreateRequest { Target = order },
                new CreateRequest { Target = new Entity("new_z")
                {
                    ["new_name"] = "Informacja o zgłoszeniu",
                    ["new_osobazglaszajaca"] = new EntityReference("contact", contactId),
                    ["new_informacjawysanadofirmid"] = order.ToEntityReference(),
                    ["statuscode"] = new OptionSetValue(1),
                    ["new_potwierdzenieprzyjecia"] = false,
                    ["new_informacjawysanado"] = new EntityReference("account", promotionAccountId.Value)
                } }
            };
            if (!string.IsNullOrWhiteSpace(request.Description))
                requests.Add(new CreateRequest { Target = new Entity("annotation")
                {
                    ["objectid"] = order.ToEntityReference(),
                    ["subject"] = "Opis problemu",
                    ["notetext"] = request.Description
                } });
            service.Execute(new ExecuteTransactionRequest { Requests = requests, ReturnResponses = false });
            return order.Id;
        }

        var orderId = service.Create(order);

        if (!string.IsNullOrWhiteSpace(request.Description))
        {
            service.Create(new Entity("annotation")
            {
                ["objectid"] = new EntityReference("new_zlecenieuslugi", orderId),
                ["subject"] = "Opis problemu",
                ["notetext"] = request.Description
            });
        }

        if (request.Photos != null)
        {
            foreach (var photo in request.Photos.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                service.Create(new Entity("annotation")
                {
                    ["objectid"] = new EntityReference("new_zlecenieuslugi", orderId),
                    ["documentbody"] = photo,
                    ["filename"] = Guid.NewGuid().ToString("N") + ".jpg",
                    ["mimetype"] = "image/jpeg"
                });
            }
        }

        // Dispatch the new request only to selected, registered providers that
        // supply this exact subject. The legacy mobile apps send provider
        // contact IDs; account IDs are also accepted for compatibility.
        var providerIds = (request.ProviderIds ?? new List<Guid>()).Distinct().ToList();
        foreach (var providerId in providerIds)
        {
            var providerAccountId = ResolveAccountOrPrimaryContact(service, providerId);
            if (!providerAccountId.HasValue) continue;

            var accountQuery = new QueryExpression("account")
            {
                ColumnSet = new ColumnSet("accountid"),
                TopCount = 1,
                Criteria = new FilterExpression()
            };
            accountQuery.Criteria.AddCondition("accountid", ConditionOperator.Equal, providerAccountId.Value);
            accountQuery.Criteria.AddCondition("businesstypecode", ConditionOperator.Equal, 100000001);
            var serviceLink = accountQuery.AddLink("new_swiadczona_usuga", "accountid", "new_klient", JoinOperator.Inner);
            serviceLink.LinkCriteria.AddCondition("new_swiadczona_usluga", ConditionOperator.Equal, request.ServiceTypeId);
            if (!service.RetrieveMultiple(accountQuery).Entities.Any()) continue;

            service.Create(new Entity("new_z")
            {
                ["new_name"] = "Informacja o zgłoszeniu",
                ["new_osobazglaszajaca"] = new EntityReference("contact", contactId),
                ["new_informacjawysanadofirmid"] = new EntityReference("new_zlecenieuslugi", orderId),
                ["statuscode"] = new OptionSetValue(1),
                ["new_potwierdzenieprzyjecia"] = false,
                ["new_informacjawysanado"] = new EntityReference("account", providerAccountId.Value)
            });
        }

        return orderId;
    }

    private static Guid? GetOrCreateLookupId(IOrganizationService service, string entityName, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var query = new QueryExpression(entityName)
        {
            ColumnSet = new ColumnSet("new_name"),
            TopCount = 1,
            Criteria = new FilterExpression()
        };
        query.Criteria.AddCondition("new_name", ConditionOperator.Equal, name.Trim());
        var existing = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        if (existing != null) return existing.Id;
        return service.Create(new Entity(entityName) { ["new_name"] = name.Trim() });
    }

    private static string ResolveLookupName(IOrganizationService service, EntityReference reference)
    {
        if (reference == null) return null;
        if (!string.IsNullOrWhiteSpace(reference.Name)) return reference.Name;
        var entity = service.Retrieve(reference.LogicalName, reference.Id, new ColumnSet(true));
        return entity.GetAttributeValue<string>("new_name")
            ?? entity.GetAttributeValue<string>("name");
    }

    private static bool ProviderOffersService(IOrganizationService service, Guid accountId, Guid serviceId)
    {
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet(false), TopCount = 1 };
        query.Criteria.AddCondition("accountid", ConditionOperator.Equal, accountId);
        query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        query.Criteria.AddCondition("businesstypecode", ConditionOperator.Equal, 100000001);
        var link = query.AddLink("new_swiadczona_usuga", "accountid", "new_klient", JoinOperator.Inner);
        link.LinkCriteria.AddCondition("new_swiadczona_usluga", ConditionOperator.Equal, serviceId);
        return service.RetrieveMultiple(query).Entities.Any();
    }

    private static Guid? ResolveAccountOrPrimaryContact(IOrganizationService service, Guid accountOrContactId)
    {
        var direct = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression()
        };
        direct.Criteria.AddCondition("accountid", ConditionOperator.Equal, accountOrContactId);
        if (service.RetrieveMultiple(direct).Entities.Any()) return accountOrContactId;

        var byContact = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression()
        };
        byContact.Criteria.AddCondition("primarycontactid", ConditionOperator.Equal, accountOrContactId);
        return service.RetrieveMultiple(byContact).Entities.FirstOrDefault()?.Id;
    }

    public OrderSummaryModel GetServiceRequest(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet(true));
        return ClientOrderRepository.HydrateOrderDetails(service, new[] { entity }).FirstOrDefault();
    }

    public ServiceProviderSummaryModel GetServiceProvider(Guid providerId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("account", providerId,
            new ColumnSet("accountid", "name", "description", "telephone1", "emailaddress1", "address1_line1", "address1_city", "address1_latitude", "address1_longitude"));
        return MapProvider(entity);
    }

    public List<OrderSummaryModel> GetServiceProviderOpinions(Guid providerId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var opinions = new QueryExpression("new_opiniaklienta")
        {
            ColumnSet = new ColumnSet("new_zlecenieuslugi"),
            Criteria = new FilterExpression()
        };
        var orderLink = opinions.AddLink("new_zlecenieuslugi", "new_zlecenieuslugi", "new_zlecenieuslugiid", JoinOperator.Inner);
        orderLink.LinkCriteria.AddCondition("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, providerId);

        var orderIds = service.RetrieveMultiple(opinions).Entities
            .Select(x => x.GetAttributeValue<EntityReference>("new_zlecenieuslugi")?.Id)
            .Where(x => x.HasValue).Select(x => x.Value).Distinct().ToArray();
        if (orderIds.Length == 0) return new List<OrderSummaryModel>();

        var orders = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression()
        };
        orders.Criteria.AddCondition("new_zlecenieuslugiid", ConditionOperator.In, orderIds.Cast<object>().ToArray());
        orders.AddOrder("createdon", OrderType.Descending);
        return ClientOrderRepository.HydrateOrderDetails(service, service.RetrieveMultiple(orders).Entities);
    }

    public List<ServiceProviderSummaryModel> GetServiceProviders(Guid contactId, GetCompaniesModel request)
    {
        if (request?.ServiceTypeId == null || request.ServiceTypeId == Guid.Empty)
            return new List<ServiceProviderSummaryModel>();

        var service = _crmFactory.CreateOrganizationService();
        if (!request.Latitude.HasValue || !request.Longitude.HasValue)
        {
            if (string.Equals(request.PlaceType, "100000001", StringComparison.Ordinal))
            {
                // "My address" is the authenticated CRM contact's saved address.
                var contact = service.Retrieve("contact", contactId,
                    new ColumnSet("new_latgeo", "new_lnggeo"));
                request.Latitude = ReadCoordinate(contact, "new_latgeo");
                request.Longitude = ReadCoordinate(contact, "new_lnggeo");
            }
            else if (string.Equals(request.PlaceType, "100000000", StringComparison.Ordinal))
            {
                // User-entered street addresses arrive as address fields in the
                // legacy mobile DTO; geocode them before distance filtering.
                var coordinates = ResolveAddressCoordinates(request);
                if (coordinates.HasValue)
                {
                    request.Latitude = coordinates.Value.Latitude;
                    request.Longitude = coordinates.Value.Longitude;
                }
            }
        }

        if (!request.Latitude.HasValue || !request.Longitude.HasValue
            || request.Latitude.Value < -90 || request.Latitude.Value > 90
            || request.Longitude.Value < -180 || request.Longitude.Value > 180)
            return new List<ServiceProviderSummaryModel>();

        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet(
                "accountid", "name", "description", "telephone1", "emailaddress1",
                "address1_line1", "address1_line2", "address1_city", "new_ulica",
                "new_kodpocztowy", "new_pastwo", "primarycontactid",
                "new_obszardzialalnosci", "businesstypecode"),
            Criteria = new FilterExpression(LogicalOperator.And)
        };

        // Only registered service-provider accounts that explicitly provide
        // the selected Dynamics subject are eligible.
        query.Criteria.AddCondition("businesstypecode", ConditionOperator.Equal, 100000001);
        var providedService = query.AddLink(
            "new_swiadczona_usuga", "accountid", "new_klient", JoinOperator.Inner);
        providedService.LinkCriteria.AddCondition(
            "new_swiadczona_usluga", ConditionOperator.Equal, request.ServiceTypeId.Value);
        query.Distinct = true;

        var radiusByOption = new Dictionary<int, double>();

        // CRM option IDs need not be sequential or encode a radius. Read the
        // actual option labels, as the legacy service did, rather than assuming values.
        var metadata = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
        {
            EntityLogicalName = "account",
            LogicalName = "new_obszardzialalnosci",
            RetrieveAsIfPublished = true
        });
        foreach (var option in ((EnumAttributeMetadata)metadata.AttributeMetadata).OptionSet.Options)
        {
            if (!option.Value.HasValue) continue;
            foreach (var label in option.Label.LocalizedLabels)
            {
                var match = System.Text.RegularExpressions.Regex.Match(label.Label ?? "",
                    @"^\s*([\d\s.,\u00A0\u202F]+)\s*km\s*$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                var number = System.Text.RegularExpressions.Regex.Replace(match.Groups[1].Value, @"\s", "");
                // Radius options are whole kilometres or fractional kilometres.
                if (System.Text.RegularExpressions.Regex.IsMatch(number, @"^\d{1,3}([.,]\d{3})+$"))
                    number = number.Replace(",", "").Replace(".", "");
                else number = number.Replace(',', '.');
                if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var km) && km > 0)
                {
                    radiusByOption[option.Value.Value] = km;
                    break;
                }
            }
        }

        var originLat = request.Latitude.Value;
        var originLng = request.Longitude.Value;
        var results = new List<ServiceProviderSummaryModel>();
        var providerAccounts = service.RetrieveMultiple(query).Entities;
        var primaryContactIds = providerAccounts
            .Select(account => account.GetAttributeValue<EntityReference>("primarycontactid")?.Id)
            .Where(id => id.HasValue)
            .Select(id => id.Value)
            .Distinct()
            .ToArray();

        var contactsById = new Dictionary<Guid, Entity>();
        if (primaryContactIds.Length > 0)
        {
            var contactQuery = new QueryExpression("contact")
            {
                ColumnSet = new ColumnSet("new_latgeo", "new_lnggeo"),
                Criteria = new FilterExpression(LogicalOperator.And)
            };
            contactQuery.Criteria.AddCondition("contactid", ConditionOperator.In,
                primaryContactIds.Cast<object>().ToArray());
            foreach (var contact in service.RetrieveMultiple(contactQuery).Entities)
                contactsById[contact.Id] = contact;
        }

        foreach (var account in providerAccounts)
        {
            var primaryContact = account.GetAttributeValue<EntityReference>("primarycontactid");
            if (primaryContact == null || !contactsById.TryGetValue(primaryContact.Id, out var contact))
                continue;

            var lat = ReadCoordinate(contact, "new_latgeo");
            var lng = ReadCoordinate(contact, "new_lnggeo");
            if (!lat.HasValue || !lng.HasValue
                || lat.Value < -90 || lat.Value > 90
                || lng.Value < -180 || lng.Value > 180)
                continue;

            var radiusOption = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
            if (!radiusOption.HasValue || !radiusByOption.TryGetValue(radiusOption.Value, out var providerRadiusKm))
                continue;

            var distanceKm = DistanceKm(originLat, originLng, lat.Value, lng.Value);
            var allowedRadiusKm = request.RadiusKm.HasValue && request.RadiusKm.Value > 0
                ? Math.Min(providerRadiusKm, request.RadiusKm.Value)
                : providerRadiusKm;
            if (distanceKm > allowedRadiusKm) continue;

            results.Add(new ServiceProviderSummaryModel
            {
                // Provider details and order records use the CRM account ID.
                Id = account.Id,
                Name = account.GetAttributeValue<string>("name"),
                Description = account.GetAttributeValue<string>("description"),
                Phone = account.GetAttributeValue<string>("telephone1"),
                Email = account.GetAttributeValue<string>("emailaddress1"),
                Address = account.GetAttributeValue<string>("address1_line1"),
                City = account.GetAttributeValue<string>("address1_city"),
                Latitude = lat.Value,
                Longitude = lng.Value,
                AverageRating = 0,
                Street = account.GetAttributeValue<EntityReference>("new_ulica")?.Name
                    ?? account.GetAttributeValue<string>("address1_line1"),
                StreetNr = account.GetAttributeValue<string>("address1_line2"),
                PostalCode = account.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Name,
                Country = account.GetAttributeValue<EntityReference>("new_pastwo")?.Name,
                BusinessArea = radiusOption.Value,
                BusinessAreaValue = providerRadiusKm.ToString(CultureInfo.InvariantCulture) + " km",
                RatingsNumber = 0,
                Rating = 0,
                Lat = lat.Value,
                Lng = lng.Value,
                Distance = (int)Math.Round(distanceKm * 1000d, 0)
            });
        }

        return results
            .OrderBy(x => DistanceKm(originLat, originLng, x.Latitude.Value, x.Longitude.Value))
            .ToList();
    }

    private (double Latitude, double Longitude)? ResolveAddressCoordinates(GetCompaniesModel request)
    {
        var apiKey = _configuration["GoogleAPIkey"]
            ?? _configuration["Google:ApiKey"]
            ?? Environment.GetEnvironmentVariable("GoogleAPIkey");
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var address = string.Join(", ", new[]
        {
            string.Join(" ", new[] { request.Street, request.Number }.Where(x => !string.IsNullOrWhiteSpace(x))),
            request.PostalCode,
            request.City
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (string.IsNullOrWhiteSpace(address)) return null;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var url = "https://maps.googleapis.com/maps/api/geocode/json?address="
                + Uri.EscapeDataString(address) + "&key=" + Uri.EscapeDataString(apiKey);
            var json = client.GetStringAsync(url).GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("status", out var status)
                || status.GetString() != "OK"
                || !document.RootElement.TryGetProperty("results", out var results)
                || results.GetArrayLength() == 0)
                return null;

            var location = results[0].GetProperty("geometry").GetProperty("location");
            return (location.GetProperty("lat").GetDouble(), location.GetProperty("lng").GetDouble());
        }
        catch
        {
            return null;
        }
    }

    private static double? ReadCoordinate(Entity entity, string attributeName)
    {
        if (entity == null || !entity.Attributes.TryGetValue(attributeName, out var raw) || raw == null)
            return null;

        if (raw is double doubleValue) return doubleValue;
        if (raw is decimal decimalValue) return (double)decimalValue;
        if (raw is int intValue) return intValue;
        if (raw is long longValue) return longValue;

        var text = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;

        // CRM values in older records may be stored as strings using either
        // decimal separator. Coordinates never use a thousands separator.
        text = text.Replace(',', '.');
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : (double?)null;
    }

    private static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double earthRadiusKm = 6371.0088;
        var dLat = (latitude2 - latitude1) * Math.PI / 180d;
        var dLng = (longitude2 - longitude1) * Math.PI / 180d;
        var a = Math.Pow(Math.Sin(dLat / 2d), 2d)
            + Math.Cos(latitude1 * Math.PI / 180d)
            * Math.Cos(latitude2 * Math.PI / 180d)
            * Math.Pow(Math.Sin(dLng / 2d), 2d);
        return earthRadiusKm * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
    }

    public List<ServiceGroupModel> GetServicesGroups(CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var langCode = DictionariesRepository.GetLanguageOptionValue(culture);
        var rootId = new Guid("E43D2DF3-DA6D-E511-80EA-3863BB35AF60");

        var subjects = service.RetrieveMultiple(new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("parentsubject", ConditionOperator.Equal, rootId) }
            }
        }).Entities;

        var translations = GetSubjectTranslations(service, langCode);

        return subjects.Select(e => new ServiceGroupModel
        {
            serviceGroupId = e.Id,
            name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
        }).OrderBy(x => x.name).ToList();
    }

    public List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture)
    {
        if (!groupId.HasValue || groupId.Value == Guid.Empty)
            return new List<ServiceIdModel>();

        var service = _crmFactory.CreateOrganizationService();
        var langCode = DictionariesRepository.GetLanguageOptionValue(culture);

        var query = new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("parentsubject", ConditionOperator.Equal, groupId.Value) }
            }
        };

        var subjects = service.RetrieveMultiple(query).Entities;
        var translations = GetSubjectTranslations(service, langCode);

        return subjects.Select(e => new ServiceIdModel
        {
            id = e.Id,
            name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
        }).OrderBy(x => x.name).ToList();
    }

    private static Dictionary<Guid, string> GetSubjectTranslations(IOrganizationService service, int langCode)
    {
        var query = new QueryExpression("new_tematy_tlumaczenia")
        {
            ColumnSet = new ColumnSet("new_temat", "new_tlumaczenie"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_jezyk", ConditionOperator.Equal, langCode),
                    new ConditionExpression("new_temat", ConditionOperator.NotNull)
                }
            }
        };

        var dict = new Dictionary<Guid, string>();
        foreach (var e in service.RetrieveMultiple(query).Entities)
        {
            var refId = e.GetAttributeValue<EntityReference>("new_temat")?.Id;
            var text = e.GetAttributeValue<string>("new_tlumaczenie");
            if (refId.HasValue && !string.IsNullOrWhiteSpace(text))
                dict[refId.Value] = text;
        }
        return dict;
    }

    private static ServiceProviderSummaryModel MapProvider(Entity e) => new()
    {
        Id = e.Id,
        Name = e.GetAttributeValue<string>("name"),
        Description = e.GetAttributeValue<string>("description"),
        Phone = e.GetAttributeValue<string>("telephone1"),
        Email = e.GetAttributeValue<string>("emailaddress1"),
        Address = e.GetAttributeValue<string>("address1_line1"),
        City = e.GetAttributeValue<string>("address1_city"),
        Latitude = e.GetAttributeValue<double?>("address1_latitude"),
        Longitude = e.GetAttributeValue<double?>("address1_longitude")
    };
}

public class ProviderOrderRepository : IProviderOrderRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public ProviderOrderRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<OrderSummaryModel> GetProviderOrders(Guid accountId, int statusCode)
    {
        var service = _crmFactory.CreateOrganizationService();
        accountId = ResolveProviderAccountId(service, accountId);
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression(LogicalOperator.And),
            TopCount = 100
        };
        query.Criteria.AddCondition("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId);
        query.Criteria.AddCondition("statuscode", ConditionOperator.Equal, statusCode);
        // Legacy accepted/completed lists require explicit provider confirmation.
        query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true);
        query.AddOrder("new_datarozpoczeciazlecenia", OrderType.Descending);
        return ClientOrderRepository.HydrateOrderDetails(service, service.RetrieveMultiple(query).Entities);
    }

    public List<OrderSummaryModel> GetPendingProviderOrders(Guid accountId)
    {
        var service = _crmFactory.CreateOrganizationService();
        accountId = ResolveProviderAccountId(service, accountId);
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression(LogicalOperator.And),
            TopCount = 100,
            Distinct = true
        };
        query.Criteria.AddCondition("statuscode", ConditionOperator.Equal, 1);
        query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, false);

        // A provider sees only an active dispatch record addressed to its CRM
        // account. This is the legacy new_z relationship, not a direct order status.
        var dispatch = query.AddLink("new_z", "new_zlecenieuslugiid", "new_informacjawysanadofirmid", JoinOperator.Inner);
        dispatch.EntityAlias = "dispatch";
        dispatch.Columns = new ColumnSet(false);
        dispatch.LinkCriteria.AddCondition("new_informacjawysanado", ConditionOperator.Equal, accountId);
        dispatch.LinkCriteria.AddCondition("statuscode", ConditionOperator.Equal, 1);
        // new_rozpoczeta_platnosc belongs to the parent new_zlecenieuslugi
        // entity, not the new_z dispatch entity. Pending provider offers are
        // dispatch records that have not yet been accepted.
        dispatch.LinkCriteria.AddCondition("new_potwierdzenieprzyjecia", ConditionOperator.Equal, false);

        query.AddOrder("new_datarozpoczeciazlecenia", OrderType.Descending);
        var account = service.Retrieve("account", accountId, new ColumnSet("primarycontactid"));
        var providerContactId = account.GetAttributeValue<EntityReference>("primarycontactid")?.Id;
        return ClientOrderRepository.HydrateOrderDetails(
            service, service.RetrieveMultiple(query).Entities, providerContactId);
    }

    private static Guid ResolveProviderAccountId(IOrganizationService service, Guid accountOrContactId)
    {
        if (accountOrContactId == Guid.Empty) return accountOrContactId;
        var accountQuery = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression()
        };
        accountQuery.Criteria.AddCondition("accountid", ConditionOperator.Equal, accountOrContactId);
        if (service.RetrieveMultiple(accountQuery).Entities.Any()) return accountOrContactId;

        var contactLookup = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression()
        };
        contactLookup.Criteria.AddCondition("primarycontactid", ConditionOperator.Equal, accountOrContactId);
        return service.RetrieveMultiple(contactLookup).Entities.FirstOrDefault()?.Id ?? accountOrContactId;
    }

    public OrderSummaryModel GetOrderDetails(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet(true));
        return ClientOrderRepository.HydrateOrderDetails(service, new[] { entity }).FirstOrDefault();
    }

    public BaseOperationResult AcceptOrder(Guid accountId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        accountId = ResolveProviderAccountId(service, accountId);
        var dispatchQuery = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_potwierdzenieprzyjecia", "statuscode"),
            TopCount = 1,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        dispatchQuery.Criteria.AddCondition("new_informacjawysanado", ConditionOperator.Equal, accountId);
        dispatchQuery.Criteria.AddCondition("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId);
        var dispatch = service.RetrieveMultiple(dispatchQuery).Entities.FirstOrDefault();
        if (dispatch == null || dispatch.GetAttributeValue<OptionSetValue>("statuscode")?.Value == 100000000)
            return new BaseOperationResult(false);

        var order = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("statuscode", "new_potwierdzenieprzyjeciazlecenia"));
        var orderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (orderStatus == 100000000 || orderStatus == 100000001
            || order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true
            || dispatch.GetAttributeValue<bool?>("new_potwierdzenieprzyjecia") == true)
            return new BaseOperationResult(false);

        // Mirror the legacy WebService acceptance transaction: mark the
        // provider dispatch as accepted and flag the order as awaiting payment.
        dispatch["new_potwierdzenieprzyjecia"] = true;
        service.Update(dispatch);
        var accepted = new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_firmaprzyjmujacazlecenie"] = new EntityReference("account", accountId),
            ["new_rozpoczeta_platnosc"] = true,
            ["new_potwierdzenieprzyjeciazlecenia"] = true,
            ["statuscode"] = new OptionSetValue(1)
        };
        service.Update(accepted);

        var otherOffers = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet(false),
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        otherOffers.Criteria.AddCondition("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId);
        var notConfirmed = otherOffers.Criteria.AddFilter(LogicalOperator.Or);
        notConfirmed.AddCondition("new_potwierdzenieprzyjecia", ConditionOperator.Null);
        notConfirmed.AddCondition("new_potwierdzenieprzyjecia", ConditionOperator.Equal, false);
        foreach (var offer in service.RetrieveMultiple(otherOffers).Entities)
        {
            offer["statuscode"] = new OptionSetValue(100000000);
            service.Update(offer);
        }
        return new BaseOperationResult(true);
    }

    public BaseOperationResult RejectOrder(Guid accountId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        accountId = ResolveProviderAccountId(service, accountId);
        var dispatchQuery = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("statuscode"),
            TopCount = 1,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        dispatchQuery.Criteria.AddCondition("new_informacjawysanado", ConditionOperator.Equal, accountId);
        dispatchQuery.Criteria.AddCondition("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId);
        var dispatch = service.RetrieveMultiple(dispatchQuery).Entities.FirstOrDefault();
        if (dispatch == null || dispatch.GetAttributeValue<OptionSetValue>("statuscode")?.Value == 100000000)
            return new BaseOperationResult(false);

        dispatch["statuscode"] = new OptionSetValue(100000000);
        service.Update(dispatch);

        var remaining = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        remaining.Criteria.AddCondition("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId);
        remaining.Criteria.AddCondition("statuscode", ConditionOperator.NotEqual, 100000000);
        if (!service.RetrieveMultiple(remaining).Entities.Any())
        {
            var order = new Entity("new_zlecenieuslugi", orderId)
            {
                ["statuscode"] = new OptionSetValue(100000002)
            };
            service.Update(order);
        }
        return new BaseOperationResult(true);
    }

    public BaseOperationResult MarkOrderAsPaid(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_oplacone"] = true,
            ["new_potwierdzenieprzyjeciazlecenia"] = true
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public OrderAcceptCostModel GetOrderAcceptCost(Guid accountId)
    {
        var service = _crmFactory.CreateOrganizationService();
        accountId = ResolveProviderAccountId(service, accountId);
        var account = service.Retrieve("account", accountId, new ColumnSet("new_cennik"));
        var priceList = account.GetAttributeValue<EntityReference>("new_cennik");
        if (priceList == null) return new OrderAcceptCostModel { Value = false };

        var query = new QueryExpression("productpricelevel")
        {
            ColumnSet = new ColumnSet("amount"),
            TopCount = 1,
            Criteria = new FilterExpression()
        };
        query.Criteria.AddCondition("pricelevelid", ConditionOperator.Equal, priceList.Id);

        var product = query.AddLink("product", "productid", "productid", JoinOperator.Inner);
        product.EntityAlias = "product";
        product.Columns = new ColumnSet("name");
        product.LinkCriteria.AddCondition("name", ConditionOperator.Equal, "Akceptacja zlecenia usługi");

        var currency = query.AddLink("transactioncurrency", "transactioncurrencyid", "transactioncurrencyid", JoinOperator.Inner);
        currency.EntityAlias = "currency";
        currency.Columns = new ColumnSet("isocurrencycode");

        var row = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        var amount = row?.GetAttributeValue<Money>("amount")?.Value;
        var currencyCode = row?.GetAttributeValue<AliasedValue>("currency.isocurrencycode")?.Value as string;
        if (!amount.HasValue || string.IsNullOrWhiteSpace(currencyCode))
            return new OrderAcceptCostModel { Value = false };

        return new OrderAcceptCostModel
        {
            Value = true,
            // The legacy endpoint exposes the amount in minor currency units.
            Price = (Math.Round(amount.Value, 2) * 100m).ToString("0.##", CultureInfo.InvariantCulture),
            Currency = currencyCode
        };
    }
}
