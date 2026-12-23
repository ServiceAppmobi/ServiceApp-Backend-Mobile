using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.API.Models;

namespace RoyalApps.Areas.api.Models.NotificationsModel;

public enum DevicePlatform
{
    Android = 100000001,
    IoS = 100000000,
    Windows = 1000000002
}

public enum PushActionType
{
    None = 0,
    ProviderServicePending = 1,
    ClientServiceAccepted = 2,
    ProviderServiceClosed = 3,
    ProviderServiceRating = 4,
    ServicePromotion = 5
}

public class DeviceRegistrationBase
{
    public string DeviceId { get; set; }

    public static string IsValid(DeviceRegistrationBase model)
    {
        if (model == null) return CommonConsts.E502;
        if (string.IsNullOrWhiteSpace(model.DeviceId)) return CommonConsts.E276;
        return null;
    }
}

public class DeviceRegistration : DeviceRegistrationBase
{
    public string Handle { get; set; }
    public DevicePlatform Platform { get; set; }
    public bool IsActive { get; set; }
    public string OperatingSystemVersion { get; set; }
    public string ServiceAppVersion { get; set; }

    public static string IsValid(DeviceRegistration model)
    {
        var error = IsValid((DeviceRegistrationBase)model);
        if (!string.IsNullOrWhiteSpace(error)) return error;
        if (string.IsNullOrWhiteSpace(model.Handle)) return CommonConsts.E277;
        if (!Enum.IsDefined(typeof(DevicePlatform), model.Platform)) return CommonConsts.E278;
        return string.Empty;
    }
}

public class BaseOperationResult
{
    public bool IsSuccess { get; set; }
    public ErrorMessage ErrorMessage { get; set; }

    public BaseOperationResult(bool isSuccess, ErrorMessage errorMessage = null)
    {
        IsSuccess = isSuccess;
        ErrorMessage = errorMessage;
    }
}
