using System.Globalization;
using System.Text;
using System.Text.Json;
using JsonMasking;
using Microsoft.AspNetCore.WebUtilities;

namespace MonixOne.OpenObservability;

/// <summary>
/// Adapts HTTP JSON and form bodies to JsonMasking.
/// Malformed or incomplete data never falls back to raw text.
/// </summary>
internal sealed class HttpBodySanitizer
{
    private static readonly Dictionary<string, Func<string, string>> _partialMasks =
        MatchAtAnyDepth([
                "email",
                "emailAddress",
                "email_address",
                "phone",
                "phoneNumber",
                "phone_number",
                "contact",
                "contactValue",
                "contact_value",
                "recipient",
                "destination",
                "number",
                "username",
                "user_name",
                "firstName",
                "first_name",
                "lastName",
                "last_name",
                "fullName",
                "full_name",
                "birthDate",
                "birth_date",
                "dateOfBirth",
                "date_of_birth",
                "cardNumber",
                "card_number",
                "ssn",
                "iban",
                "password",
                "passwd",
                "pwd",
                "oldPassword",
                "old_password",
                "newPassword",
                "new_password",
                "currentPassword",
                "current_password",
                "secret",
                "clientSecret",
                "client_secret",
                "client-secret",
                "token",
                "accessToken",
                "access_token",
                "refreshToken",
                "refresh_token",
                "idToken",
                "id_token",
                "id_token_hint",
                "token_hint",
                "sessionToken",
                "session_token",
                "bearerToken",
                "bearer_token",
                "authorization",
                "cookie",
                "cookies",
                "set-cookie",
                "apiKey",
                "api_key",
                "api-key",
            ])
            .ToDictionary(
                field => field,
                _ => (Func<string, string>)MaskValue,
                StringComparer.OrdinalIgnoreCase
            );

    private static readonly string[] _sensitiveFields =
    [
        .. _partialMasks.Keys,
        .. MatchAtAnyDepth([
            "code",
            "otp",
            "otpCode",
            "otp_code",
            "otpGrant",
            "otp_grant",
            "passkeyGrant",
            "passkey_grant",
            "authorizationCode",
            "authorization_code",
            "codeVerifier",
            "code_verifier",
            "verificationCode",
            "verification_code",
            "confirmationCode",
            "confirmation_code",
            "challenge",
            "codeChallenge",
            "code_challenge",
            "nonce",
            "credential",
            "credentials",
            "assertion",
            "signature",
            "clientDataJSON",
            "attestationObject",
            "authenticatorData",
            "userHandle",
            "allowCredentials",
            "excludeCredentials",
            "privateKey",
            "private_key",
            "signingKey",
            "signing_key",
            "hmacKey",
            "hmac_key",
            "cvv",
            "text",
            "body",
            "html",
            // Arbitrary error descriptions may contain reflected secrets.
            "message",
            "detail",
            "errorDescription",
            "error_description",
            "errorMessage",
            "error_message",
            "exception",
            "stackTrace",
            "stack_trace",
        ]),
        "claims.*.value",
        "*.claims.*.value",
    ];

    private static readonly string[] _formFields = [.. _sensitiveFields, "state"];
    private static readonly string[] _messageFormFields = [.. _formFields, "from", "to"];

    private static IEnumerable<string> MatchAtAnyDepth(string[] fields) =>
        fields.SelectMany(field => new[] { field, "*." + field });

    internal string Sanitize(string body, string? contentType)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;
        if (Encoding.UTF8.GetByteCount(body) >= HttpLoggingConfiguration.BodyLimitBytes)
            return "[omitted: body_limit]";

        try
        {
            var mediaType = contentType?.Split(';', 2)[0].Trim();
            string masked;
            if (
                string.Equals(
                    mediaType,
                    "application/x-www-form-urlencoded",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                // Decode field names and repeated values with the platform parser.
                // Apply the library's field rules to each value, preserving repeated fields.
                var form = QueryHelpers.ParseQuery(body);
                var fields = form.ContainsKey("Body") ? _messageFormFields : _formFields;
                masked = JsonSerializer.Serialize(
                    form.ToDictionary(
                        field => field.Key,
                        field =>
                            field
                                .Value.Select(value =>
                                {
                                    var json = JsonSerializer.Serialize(
                                        new Dictionary<string, string?> { [field.Key] = value }
                                    );
                                    using var document = JsonDocument.Parse(
                                        json.MaskFields(fields, "[REDACTED]", _partialMasks)
                                    );
                                    return document.RootElement.GetProperty(field.Key).GetString();
                                })
                                .ToArray()
                    )
                );
            }
            else if (
                string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true
            )
            {
                using var document = JsonDocument.Parse(
                    body,
                    new JsonDocumentOptions { MaxDepth = 32 }
                );
                if (
                    document.RootElement.ValueKind
                    is not (JsonValueKind.Object or JsonValueKind.Array)
                )
                    return "[omitted: unsupported_json_root]";

                // JsonMasking 2.0.0 skips partial callbacks for a root array.
                // A neutral object wrapper uses its existing recursive implementation instead.
                var rootArray = document.RootElement.ValueKind == JsonValueKind.Array;
                masked = (rootArray ? "{\"items\":" + body + "}" : body).MaskFields(
                    _sensitiveFields,
                    "[REDACTED]",
                    _partialMasks
                );
                if (rootArray)
                {
                    using var wrapper = JsonDocument.Parse(masked);
                    masked = wrapper.RootElement.GetProperty("items").GetRawText();
                }
            }
            else
                return "[omitted: unsupported_content_type]";

            return Encoding.UTF8.GetByteCount(masked) > HttpLoggingConfiguration.BodyLimitBytes
                ? "[omitted: masked_body_limit]"
                : masked;
        }
        catch (JsonException)
        {
            return "[omitted: invalid_json]";
        }
        catch (InvalidOperationException)
        {
            // JsonMasking only accepts JSON objects and arrays.
            // Duplicate property names are also rejected instead of leaking the payload.
            return "[omitted: invalid_json]";
        }
        catch (ArgumentException)
        {
            return "[omitted: invalid_json]";
        }
    }

    private static string MaskValue(string value)
    {
        var characters = StringInfo.ParseCombiningCharacters(value);
        return characters.Length > 12
            ? value[..characters[3]] + "***" + value[characters[^2]..]
            : "[REDACTED]";
    }
}
