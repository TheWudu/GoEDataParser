using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace GoEDataParser.Downloader.ConsumptionDownloader;

public partial class NetOoeConsumptionDownloader : IConsumptionDownloader
{
    private const string BaseUrl = "https://eservice.netzooe.at";
    private const string KeycloakAuthUrl = "https://login.netzooe.at/realms/ng/protocol/openid-connect";
    private const string ClientId = "e-portal";
    private const string RedirectUri = BaseUrl + "/app/portal/dashboard";
    private readonly HttpClientHandler _handler;
    private readonly HttpClient _client;
    
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true};

    private string _contractAccountNumber = string.Empty;
    private string _xsrfToken = string.Empty;
    
    private string _egId = string.Empty;
    private string _egName = string.Empty;
    private string _smartMeterPoint = string.Empty;

    public NetOoeConsumptionDownloader()
    {
        var cookieContainer = new CookieContainer();

        _handler = new HttpClientHandler
        {
            CookieContainer = cookieContainer,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = true,
            AllowAutoRedirect = false
        };

        _client = new HttpClient(_handler);
        _client.BaseAddress = new Uri(BaseUrl);
        // The login host answers 403 to requests without a User-Agent.
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0");
    }

    public async Task<bool> Login(string username, string password)
    {
        var accessToken = await GetAccessToken(username, password);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        Console.WriteLine("Login: OK");

        return await GetSession() && await GetXsrfToken();
    }

    private async Task<string> GetAccessToken(string username, string password)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Guid.NewGuid().ToString();

        var authUrl = $"{KeycloakAuthUrl}/auth"
                      + $"?client_id={ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}"
                      + $"&response_mode=fragment&response_type=code&scope=openid"
                      + $"&state={state}&nonce={Guid.NewGuid()}"
                      + $"&code_challenge={challenge}&code_challenge_method=S256";

        var loginPage = await _client.GetAsync(authUrl);
        loginPage.EnsureSuccessStatusCode();
        var html = await loginPage.Content.ReadAsStringAsync();

        // The login page is a React theme without <form>; the action is part of the embedded kcContext.
        var match = LoginActionRegex().Match(html);
        if (!match.Success)
            throw new Exception("Login action not found on Keycloak login page");

        var loginAction = match.Groups[1].Value.Replace("\\/", "/").Replace("\\u0026", "&").Replace("&amp;", "&");

        var loginResponse = await _client.PostAsync(loginAction, new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("username", username),
            new KeyValuePair<string, string>("password", password),
            new KeyValuePair<string, string>("credentialId", string.Empty)
        ]));

        var location = loginResponse.Headers.Location;
        if (loginResponse.StatusCode != HttpStatusCode.Found || location is null)
            throw new Exception($"Keycloak login failed: {(int)loginResponse.StatusCode}");

        // response_mode=fragment: the code is in the fragment of the redirect, which must not be followed.
        var fragment = HttpUtility.ParseQueryString(location.Fragment.TrimStart('#'));
        if (fragment["state"] != state || string.IsNullOrEmpty(fragment["code"]))
            throw new Exception("Keycloak redirect contains no authorization code");

        var tokenResponse = await _client.PostAsync($"{KeycloakAuthUrl}/token", new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("client_id", ClientId),
            new KeyValuePair<string, string>("code", fragment["code"]!),
            new KeyValuePair<string, string>("redirect_uri", RedirectUri),
            new KeyValuePair<string, string>("code_verifier", verifier)
        ]));
        tokenResponse.EnsureSuccessStatusCode();

        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        return tokenJson.RootElement.GetProperty("access_token").GetString()
               ?? throw new Exception("No access token returned");
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex("\"loginAction\"\\s*:\\s*\"([^\"]+)\"")]
    private static partial Regex LoginActionRegex();

    private async Task<bool> GetSession()
    {
        var sessionResponse = await _client.GetAsync("/service/v1.0/session");
        sessionResponse.EnsureSuccessStatusCode();

        Console.WriteLine($"Session: {sessionResponse.StatusCode}");
        
        return sessionResponse.IsSuccessStatusCode;
    }

    private async Task<bool> GetXsrfToken()
    {
        // ------------------------
        // 2. GET CSRF TOKEN
        // ------------------------
        var csrfResponse = await _client.GetAsync("/service/v1.0/session/csrf");
        csrfResponse.EnsureSuccessStatusCode();

        // Extract XSRF-TOKEN from cookies
        var cookies = _handler.CookieContainer.GetCookies(new Uri(BaseUrl));

        foreach (Cookie cookie in cookies)
        {
            if (cookie.Name == "XSRF-TOKEN")
            {
                _xsrfToken = cookie.Value;
            }
        }

        if (string.IsNullOrEmpty(_xsrfToken))
            throw new Exception("CSRF token not found");

        _client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", _xsrfToken);

        return csrfResponse.IsSuccessStatusCode;
    }

    private async Task GetPodData()
    {
        var podsResponse = await _client.GetAsync("/service/v1.0/dashboard/ecPodList");
        podsResponse.EnsureSuccessStatusCode();

        var pods = JsonSerializer.Deserialize<List<EcPod>>(await podsResponse.Content.ReadAsStringAsync(), _jsonOptions);
        var consumptionPod = pods?.FirstOrDefault(p => !p.Generation && p.Branch == "STROM");
        if (consumptionPod is null)
            throw new Exception("Unable to find consumption pod");

        var detailResponse = await _client.GetAsync(
            $"/service/v1.0/dashboard/podDetail/{consumptionPod.Pod}?initialOnly=false&includeMessages=false&includeFeatures=false");
        detailResponse.EnsureSuccessStatusCode();

        var detail = JsonSerializer.Deserialize<PodDetailResponse>(await detailResponse.Content.ReadAsStringAsync(), _jsonOptions);
        var timeslice = detail?.EnergyCommunityData.Timeslices.FirstOrDefault();
        var contractAccount = detail?.Contracts.FirstOrDefault()?.ContractAccount;
        if (detail is null || timeslice is null || contractAccount is null)
            throw new Exception("Pod has no energy community or contract account");

        _smartMeterPoint = detail.MeterPointAdministrationNumber;
        _contractAccountNumber = contractAccount.ContractAccountNumber;
        _egId = timeslice.EnergyCommunityId;
        _egName = timeslice.EnergyCommunityName;

        Console.WriteLine($"EnergyCommunity: {_egId} / {_egName}");
        Console.WriteLine($"SmartmeterPoint: {_smartMeterPoint}");
    }

    public async Task<bool> DownloadCsv(DateTime fromDate, DateTime toDate, string fileName)
    {
        await GetPodData();

        // ------------------------
        // 3. DOWNLOAD DATA
        // ------------------------
        var pods = new[]
        {
            new
            {
                energyCommunityId = _egId,
                energyCommunityName = _egName,
                type = "ENERGY_COMMUNITY_CONSUMPTION_PER_CONTRIBUTION_FACTOR",
                bestAvailableGranularity = "QUARTER_OF_AN_HOUR",
                meterPointAdministrationNumber = _smartMeterPoint,
                contractAccountNumber = _contractAccountNumber,
                timerange = new
                {
                    from = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    to = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                }
            },
            new
            {
                energyCommunityId = _egId,
                energyCommunityName = _egName,
                type = "ENERGY_COMMUNITY_OWN_COVERAGE",
                bestAvailableGranularity = "QUARTER_OF_AN_HOUR",
                meterPointAdministrationNumber = _smartMeterPoint,
                contractAccountNumber = _contractAccountNumber,
                timerange = new
                {
                    from = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    to = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                }
            }
        };

        var csvDownloadObject = new
        {
            pods,
            dimension = "ENERGY",
            typesToExclude = Array.Empty<string>()
        };

        // Convert to JSON string
        string csvDownload = JsonSerializer.Serialize(csvDownloadObject, _jsonOptions);
        
        var request = new HttpRequestMessage(HttpMethod.Post,
            "/service/v1.0/consumptions/profile/active/download");

        request.Content = new StringContent(csvDownload, Encoding.UTF8, "application/json");

        request.Headers.Add("Accept", "application/json, text/plain, */*");

        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var content = await response.Content.ReadAsByteArrayAsync();

        // Save file
        await File.WriteAllBytesAsync(fileName, content);

        Console.WriteLine($"Download complete, written to: {fileName}");

        return response.IsSuccessStatusCode;
    }

}