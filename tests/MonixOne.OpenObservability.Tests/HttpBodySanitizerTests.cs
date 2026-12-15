using System.Text.Json;
using Shouldly;
using Xunit;

namespace MonixOne.OpenObservability.Tests;

public sealed class HttpBodySanitizerTests
{
    [Theory]
    [InlineData("email", "eshulakovsky@example.ru", "esh***ru")]
    [InlineData("ACCESS_TOKEN", "abcdefghijklm", "abc***lm")]
    [InlineData("password", "abcdefghijkl", "[REDACTED]")]
    [InlineData("otp", "123456", "[REDACTED]")]
    [InlineData("email", "a@b.ru", "[REDACTED]")]
    [InlineData("secret", "", "[REDACTED]")]
    [InlineData("safe", "abcdefghijklm", "abcdefghijklm")]
    [InlineData("token", "😀😀😀😀😀😀😀", "[REDACTED]")]
    [InlineData("token", "😀😀😀😀😀😀😀😀😀😀😀😀😀", "😀😀😀***😀😀")]
    public void SensitiveStrings_PreserveOnlyABoundedPreview(
        string field,
        string value,
        string expected
    )
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { [field] = value });

        var masked = new HttpBodySanitizer().Sanitize(body, "application/json");

        using var document = JsonDocument.Parse(masked);
        document.RootElement.GetProperty(field).GetString().ShouldBe(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedFields_HaveTheSamePolicyInObjectsAndRootArrays(bool rootArray)
    {
        const string item =
            """{"users":[{"Email":"eshulakovsky@example.ru","otp":"123456","safe":"visible"}]}""";
        var masked = new HttpBodySanitizer().Sanitize(
            rootArray ? "[" + item + "]" : item,
            "application/problem+json"
        );

        using var document = JsonDocument.Parse(masked);
        var root = rootArray ? document.RootElement[0] : document.RootElement;
        var user = root.GetProperty("users")[0];
        user.GetProperty("Email").GetString().ShouldBe("esh***ru");
        user.GetProperty("otp").GetString().ShouldBe("[REDACTED]");
        user.GetProperty("safe").GetString().ShouldBe("visible");
        masked.ShouldNotContain("eshulakovsky");
    }

    [Fact]
    public void EncodedFormFields_MaskEveryRepeatedValueWithTheSamePolicy()
    {
        var masked = new HttpBodySanitizer().Sanitize(
            "em%61il=eshulakovsky%40example.ru&email=second%40example.ru&otp=123456&safe=visible&safe=another",
            "application/x-www-form-urlencoded; charset=utf-8"
        );

        using var document = JsonDocument.Parse(masked);
        document
            .RootElement.GetProperty("email")
            .EnumerateArray()
            .Select(value => value.GetString())
            .ShouldBe(["esh***ru", "sec***ru"]);
        document.RootElement.GetProperty("otp")[0].GetString().ShouldBe("[REDACTED]");
        document
            .RootElement.GetProperty("safe")
            .EnumerateArray()
            .Select(value => value.GetString())
            .ShouldBe(["visible", "another"]);
    }

    [Fact]
    public void IdentityPayload_PreservesMetadataAndMasksCredentialsAndPersonalData()
    {
        const string body = """
            {
              "client_id":"mobile-app",
              "token_type":"Bearer",
              "errorCode":"validation_failed",
              "error_description":"Invalid request: private-reflected-value",
              "failure_summary":"The request failed validation",
              "items":[{
                "requestId":"req-42",
                "challengeId":"challenge-42",
                "codeChallengeMethod":"S256",
                "emailConfirmed":true,
                "phoneNumberConfirmed":false,
                "messageId":"msg-42",
                "otpExpiresAt":"2026-12-15T07:00:00Z",
                "code":"123456",
                "OtpGrant":"private-otp-grant",
                "PasskeyGrant":"private-passkey-grant",
                "HTML":"<p>Your OTP is 123456</p>",
                "claims":[{"type":"email","value":"private@example.test","source":"identity"}]
              }]
            }
            """;

        var masked = new HttpBodySanitizer().Sanitize(body, "application/problem+json");

        using var document = JsonDocument.Parse(masked);
        var root = document.RootElement;
        root.GetProperty("client_id").GetString().ShouldBe("mobile-app");
        root.GetProperty("token_type").GetString().ShouldBe("Bearer");
        root.GetProperty("errorCode").GetString().ShouldBe("validation_failed");
        root.GetProperty("failure_summary").GetString().ShouldBe("The request failed validation");
        root.GetProperty("error_description").GetString().ShouldBe("[REDACTED]");
        var detail = root.GetProperty("items")[0];
        detail.GetProperty("requestId").GetString().ShouldBe("req-42");
        detail.GetProperty("challengeId").GetString().ShouldBe("challenge-42");
        detail.GetProperty("codeChallengeMethod").GetString().ShouldBe("S256");
        detail.GetProperty("emailConfirmed").GetBoolean().ShouldBeTrue();
        detail.GetProperty("phoneNumberConfirmed").GetBoolean().ShouldBeFalse();
        detail.GetProperty("messageId").GetString().ShouldBe("msg-42");
        detail.GetProperty("otpExpiresAt").GetString().ShouldBe("2026-12-15T07:00:00Z");
        detail.GetProperty("claims")[0].GetProperty("type").GetString().ShouldBe("email");
        detail.GetProperty("claims")[0].GetProperty("source").GetString().ShouldBe("identity");
        detail.GetProperty("claims")[0].GetProperty("value").GetString().ShouldBe("[REDACTED]");
        masked.ShouldNotContain("private");
        masked.ShouldNotContain("123456");
    }

    [Fact]
    public void MessageForm_HidesRecipientsAndOtpInBody()
    {
        var masked = new HttpBodySanitizer().Sanitize(
            "From=%2B15551234567&To=%2B15557654321&Body=Your+OTP+is+123456&messageId=msg-42",
            "application/x-www-form-urlencoded"
        );

        using var document = JsonDocument.Parse(masked);
        var root = document.RootElement;
        root.GetProperty("From")[0].GetString().ShouldBe("[REDACTED]");
        root.GetProperty("To")[0].GetString().ShouldBe("[REDACTED]");
        root.GetProperty("Body")[0].GetString().ShouldBe("[REDACTED]");
        root.GetProperty("messageId")[0].GetString().ShouldBe("msg-42");
    }

    [Theory]
    [InlineData("{\"email\":\"first@example.ru\",\"email\":\"second@example.ru\"}")]
    [InlineData("{\"token\":\"incomplete")]
    public void InvalidJson_NeverFallsBackToAPartiallyVisibleRawBody(string body)
    {
        new HttpBodySanitizer()
            .Sanitize(body, "application/json")
            .ShouldBe("[omitted: invalid_json]");
    }
}
