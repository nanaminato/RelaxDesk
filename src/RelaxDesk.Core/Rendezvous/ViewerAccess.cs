using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Core.Rendezvous;

public sealed record ViewerRedemption(string Code);
public sealed record ViewerApproval(string Action, string Code);
public sealed record ApprovalResult(string Status, string Code, string Fingerprint);
public sealed record ViewerRoute(Guid ServerId, bool DirectOnly);
public enum ViewerAccessState { Inactive, Active, Revoked }
public sealed record ViewerStatusResult(Guid ServerId, string State);

public static class ViewerAccess
{
    public const string RedeemPath = "/v1/viewer/redeem";
    public const string ApprovalPath = "/v1/viewer/approval";
    public const string StatusPath = "/v1/viewer/status";
    public const string LookupPath = "/v1/directory/lookup";
    public const string RoutePath = "/v1/viewer/route";
    public const string ChallengeHeader = "RelaxDesk-Viewer-Challenge";
    public const string IdentityHeader = "RelaxDesk-Viewer-Key";
    public const string SignatureHeader = "RelaxDesk-Viewer-Signature";

    public static Uri? AdminPage(string address, bool approval = false)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 || origin.Query.Length != 0 ||
            origin.Fragment.Length != 0) return null;
        return new Uri(origin, approval ? "/admin/#approve" : "/admin/");
    }

    public static string KeyName(DeviceDirectorySettings settings) =>
        "RelaxDesk.RelayViewer.v1." + Hash($"{settings.Origin.GetLeftPart(UriPartial.Authority)}|{settings.ServerId:N}");

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static byte[] Transcript(Guid server, string nonce, string path, string subject, string ephemeral, string identity) =>
        JsonSerializer.SerializeToUtf8Bytes(new[] { "RelaxDesk Viewer v1", server.ToString("N"), nonce, path, subject, ephemeral, identity });

    // Old servers receive exactly the same initial request. Only a challenge for
    // the configured namespace can trigger a local device signature.
    internal static async Task<HttpResponseMessage> Post(HttpClient client, Uri origin, Guid server, string path,
        object body, string subject, string ephemeral, Func<ECDsa>? openKey, CancellationToken ct)
    {
        using var initial = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, path))
            { Content = JsonContent.Create(path == RedeemPath ? new ViewerRedemption("") : body) };
        var response = await client.SendAsync(initial, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || openKey is null ||
            !response.Headers.TryGetValues(ChallengeHeader, out var values))
        {
            if (path != RedeemPath) return response;
            response.Dispose();
            throw new AuthenticationException("Viewer activation unavailable");
        }
        string challenge;
        using (response) challenge = string.Join(",", values);
        var parts = challenge.Split('.');
        if (parts.Length != 2 || parts[0] != server.ToString("N") || !DeviceDirectoryProtocol.IsHash(parts[1]))
            throw new AuthenticationException("Unexpected Viewer challenge");
        using var key = openKey();
        string identity = DeviceIdentity.Export(key);
        var proof = key.SignData(Transcript(server, parts[1], path, subject, ephemeral, identity).AsSpan(),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var retry = new HttpRequestMessage(HttpMethod.Post, initial.RequestUri) { Content = JsonContent.Create(body) };
        retry.Headers.Add(ChallengeHeader, parts[1]);
        retry.Headers.Add(IdentityHeader, identity);
        retry.Headers.Add(SignatureHeader, Convert.ToBase64String(proof));
        return await client.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }
}
