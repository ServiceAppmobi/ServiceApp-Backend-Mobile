namespace RoyalApps.Areas.api.Models.AccountModel;

public class UserProfileExtend
{
    public Guid? Id { get; set; }
    public string Login { get; set; }
    public string FirstName { get; set; }
    public string LastName { get; set; }
    public string Email { get; set; }
    public string Phone { get; set; }
    public string CountryId { get; set; }
    public string Address { get; set; }
    public string City { get; set; }
    public string PostalCode { get; set; }
    public int? AccountTypeId { get; set; }
    public string StripeCustomerId { get; set; }
    public string PhotoBase64 { get; set; }
}

public class ChangePasswordRequest
{
    public string OldPassword { get; set; }
    public string NewPassword { get; set; }
    public string ConfirmPassword { get; set; }
}

public class PasswordResetRequest
{
    public string Login { get; set; }
    public string Email { get; set; }
    public string Phone { get; set; }
}

public class TokenRequest
{
    public string UserName { get; set; }
    public string Password { get; set; }
}

public class UploadUserPhoto
{
    public string ImageBase64 { get; set; }
}

public class ServiceEnabledResponse
{
    public bool ServiceEnabled { get; set; }
}

public class CreditCard
{
    public string Number { get; set; }
    public string CardHolderName { get; set; }
    public int ExpirationMonth { get; set; }
    public int ExpirationYear { get; set; }
    public string Cvv { get; set; }
    public int? CardTypeId { get; set; }
}
