using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services.OAuth;

/// <summary>
/// Which Dropbox or Google account a sign-in belongs to (owner, 2 December
/// 2026, U292 decision 3): signing in to another account is another place for
/// the backups, so the destination keeps the account's id. OneDrive's drive id
/// plays that part already (<see cref="OneDriveDiscovery"/>).
/// </summary>
public sealed class CloudAccountIdentity
{
    public sealed record Account(string Id, string? Email);

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient _http;
    public CloudAccountIdentity(HttpClient? http = null) => _http = http ?? SharedHttp;

    /// <summary>Test seam.</summary>
    internal static Func<DestinationKind, string, CancellationToken, Task<Account?>>? Override;

    internal static bool AppliesTo(DestinationKind kind) => kind is DestinationKind.DropboxAppScoped or DestinationKind.DropboxFullAccess or DestinationKind.GoogleDrive;

    /// <summary>The account of <paramref name="tokenJson"/>, or null when it
    /// can't be told (no or expired access token, no network): never an error.</summary>
    public async Task<Account?> FindAsync(DestinationKind kind, string tokenJson, CancellationToken ct)
    {
        if (!AppliesTo(kind)) return null;
        if (Override is { } fake) return await fake(kind, tokenJson, ct).ConfigureAwait(false);
        try
        {
            using var token = JsonDocument.Parse(tokenJson);
            if (!token.RootElement.TryGetProperty("access_token", out var access) || access.GetString() is not { Length: > 0 } bearer) return null;
            if (token.RootElement.TryGetProperty("expiry", out var expiry) && DateTimeOffset.TryParse(expiry.GetString(), out var expires)
                && expires < DateTimeOffset.UtcNow.AddMinutes(1)) return null;
            using var request = kind == DestinationKind.GoogleDrive
                ? new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/drive/v3/about?fields=user(permissionId,emailAddress)")
                : new HttpRequestMessage(HttpMethod.Post, "https://api.dropboxapi.com/2/users/get_current_account")
                    { Content = new StringContent("null", Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return Parse(kind, body.RootElement);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            AppLogger.For(nameof(CloudAccountIdentity)).Information(ex, "Could not tell which {Kind} account this sign-in belongs to", kind);
            return null;
        }
    }

    internal static Account? Parse(DestinationKind kind, JsonElement body)
    {
        static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (kind == DestinationKind.GoogleDrive)
        {
            var user = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("user", out var u) ? u : default;
            return Text(user, "permissionId") is { Length: > 0 } id ? new Account("google:" + id, Text(user, "emailAddress")) : null;
        }
        return Text(body, "account_id") is { Length: > 0 } account ? new Account(account, Text(body, "email")) : null;
    }
}
