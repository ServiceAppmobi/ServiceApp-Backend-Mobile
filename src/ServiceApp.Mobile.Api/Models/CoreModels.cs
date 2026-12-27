using Newtonsoft.Json;

namespace RoyalApps.Areas.API.Models;

public class ErrorMessage
{
    public string? Code { get; set; }
    public string? Message { get; set; }
}

public class AuthorizationUser
{
    public string? userStatus { get; set; }
    public string? userName { get; set; }
    public string? userId { get; set; }
}

public class AccountTypeModel
{
    public int? id { get; set; }
    public string? name { get; set; }
}

public class TokenResponseModel
{
    [JsonProperty("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonProperty("token_type")]
    public string TokenType { get; set; } = "bearer";

    [JsonProperty("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonProperty("userName")]
    public string UserName { get; set; } = string.Empty;

    [JsonProperty("accountTypeId")]
    public string AccountTypeId { get; set; } = string.Empty;

    [JsonProperty(".issued")]
    public string Issued { get; set; } = string.Empty;

    [JsonProperty(".expires")]
    public string Expires { get; set; } = string.Empty;
}

public class OAuthErrorModel
{
    [JsonProperty("error")]
    public string Error { get; set; } = string.Empty;

    [JsonProperty("error_description", NullValueHandling = NullValueHandling.Ignore)]
    public string? ErrorDescription { get; set; }
}

public class SocialTokenResponseModel : TokenResponseModel
{
    public string Email { get; set; }
    public string FirstName { get; set; }
    public string LastName { get; set; }
    public string ProfileImage { get; set; }
    public string Locale { get; set; }
}
