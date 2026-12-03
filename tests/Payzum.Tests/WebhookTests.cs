using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Payzum.Tests;

/// <summary>
/// The webhook vectors are the cross-language oracle: every SDK must accept and
/// reject exactly the same deliveries.
/// </summary>
public sealed class WebhookTests
{
    private static readonly Lazy<Corpus> Shared = new(LoadCorpus);

    private static readonly JsonSerializerOptions CorpusOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private sealed class Corpus
    {
        public string Secret { get; set; } = string.Empty;

        public int ReplayWindowSeconds { get; set; }

        public Dictionary<string, Scheme> Schemes { get; set; } = new();

        public sealed class Scheme
        {
            public List<Case> Cases { get; set; } = new();

            public List<ReplayCase> ReplayCases { get; set; } = new();
        }

        public sealed class Case
        {
            public string Name { get; set; } = string.Empty;

            public string Body { get; set; } = string.Empty;

            public string Signature { get; set; } = string.Empty;

            public bool Valid { get; set; }
        }

        public sealed class ReplayCase
        {
            public string Name { get; set; } = string.Empty;

            public string Body { get; set; } = string.Empty;

            public string Signature { get; set; } = string.Empty;

            public long Now { get; set; }

            public bool Accept { get; set; }
        }
    }

    private static Corpus LoadCorpus()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "testdata", "webhook-signatures.json");
        using var stream = File.OpenRead(path);

        return JsonSerializer.Deserialize<Corpus>(stream, CorpusOptions)
            ?? throw new InvalidOperationException("the corpus could not be read");
    }

    private static Dictionary<string, string> Headers(string name, string signature) =>
        new(StringComparer.OrdinalIgnoreCase) { [name] = signature };

    [Theory]
    [InlineData("payment_ipn", "x-nowpayments-sig", true)]
    [InlineData("mass_payout", "X-Payzum-Signature", true)]
    [InlineData("coinpayments_ipn", "HMAC", false)]
    public void EveryVectorMatches(string scheme, string header, bool timed)
    {
        var corpus = Shared.Value;
        var verifier = new WebhookVerifier(corpus.Secret, TimeSpan.FromSeconds(corpus.ReplayWindowSeconds));
        var spec = corpus.Schemes[scheme];
        var now = DateTimeOffset.FromUnixTimeSeconds(1_788_000_000);

        foreach (var testCase in spec.Cases)
        {
            var accepted = Accepts(verifier, scheme, testCase.Body, Headers(header, testCase.Signature), timed ? now : null);

            Assert.True(accepted == testCase.Valid, $"{scheme}/{testCase.Name}: expected valid={testCase.Valid}");
        }

        foreach (var testCase in spec.ReplayCases)
        {
            var accepted = Accepts(
                verifier, scheme, testCase.Body,
                Headers(header, testCase.Signature),
                timed ? DateTimeOffset.FromUnixTimeSeconds(testCase.Now) : null);

            Assert.True(accepted == testCase.Accept, $"{scheme}/replay/{testCase.Name}");
        }
    }

    private static bool Accepts(
        WebhookVerifier verifier, string scheme, string body, Dictionary<string, string> headers, DateTimeOffset? now)
    {
        try
        {
            switch (scheme)
            {
                case "payment_ipn":
                    verifier.VerifyPaymentIpn(body, headers, now);
                    break;
                case "mass_payout":
                    verifier.VerifyMassPayout(body, headers, now);
                    break;
                case "coinpayments_ipn":
                    verifier.VerifyCoinPaymentsIpn(body, headers);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scheme));
            }

            return true;
        }
        catch (PayzumSignatureException)
        {
            return false;
        }
    }

    [Fact]
    public void TheMassPayoutHeaderDoesNotSatisfyAPaymentIpn()
    {
        var corpus = Shared.Value;
        var verifier = new WebhookVerifier(corpus.Secret);
        var valid = corpus.Schemes["payment_ipn"].Cases[0];

        var error = Assert.Throws<PayzumSignatureException>(() =>
            verifier.VerifyPaymentIpn(valid.Body, Headers("X-Payzum-Signature", valid.Signature),
                DateTimeOffset.FromUnixTimeSeconds(1_788_000_000)));

        Assert.Equal(PayzumSignatureException.MissingHeader, error.Reason);
    }

    [Fact]
    public void ASha256SignatureDoesNotSatisfyTheSha512Verifier()
    {
        var corpus = Shared.Value;
        var verifier = new WebhookVerifier(corpus.Secret);
        var payout = corpus.Schemes["mass_payout"].Cases[0];

        Assert.Throws<PayzumSignatureException>(() =>
            verifier.VerifyPaymentIpn(payout.Body, Headers("x-nowpayments-sig", payout.Signature),
                DateTimeOffset.FromUnixTimeSeconds(1_788_000_000)));
    }

    [Theory]
    [InlineData("X-NowPayments-Sig")]
    [InlineData("x-nowpayments-sig")]
    [InlineData("HTTP_X_NOWPAYMENTS_SIG")]
    public void EveryHeaderSpellingIsAccepted(string spelling)
    {
        var corpus = Shared.Value;
        var verifier = new WebhookVerifier(corpus.Secret);
        var valid = corpus.Schemes["payment_ipn"].Cases[0];

        var payload = verifier.VerifyPaymentIpn(valid.Body, Headers(spelling, valid.Signature),
            DateTimeOffset.FromUnixTimeSeconds(1_788_000_000));

        Assert.Equal("finished", payload["payment_status"]);
    }

    [Fact]
    public void AHeaderThatDisagreesWithTheSignedEventIdIsRejected()
    {
        var corpus = Shared.Value;
        var verifier = new WebhookVerifier(corpus.Secret);
        var valid = corpus.Schemes["payment_ipn"].Cases[0];

        var headers = Headers("x-nowpayments-sig", valid.Signature);
        headers[WebhookVerifier.EventIdHeader] = "ipn_forged";

        var error = Assert.Throws<PayzumSignatureException>(() =>
            verifier.VerifyPaymentIpn(valid.Body, headers, DateTimeOffset.FromUnixTimeSeconds(1_788_000_000)));

        Assert.Equal(PayzumSignatureException.BadSignature, error.Reason);
    }

    [Fact]
    public void TheSignedEventIdIsReadFromAnyOfTheThreeFieldNames()
    {
        Assert.Equal("a", WebhookVerifier.EventIdFromPayload(new Dictionary<string, object?> { ["event_id"] = "a" }));
        Assert.Equal("b", WebhookVerifier.EventIdFromPayload(new Dictionary<string, object?> { ["eventId"] = "b" }));
        Assert.Equal("c", WebhookVerifier.EventIdFromPayload(new Dictionary<string, object?> { ["ipn_id"] = "c" }));
        Assert.Null(WebhookVerifier.EventIdFromPayload(new Dictionary<string, object?>()));
    }

    [Fact]
    public void FiveEventTypesAreTypedIncludingTheSecurityOnes()
    {
        Assert.Equal(5, WebhookVerifier.IpnEventTypes.Length);
        Assert.True(WebhookVerifier.IsIpnEventType("wrong_token_received"));
        Assert.True(WebhookVerifier.IsIpnEventType("suspicious_token_received"));
        Assert.False(WebhookVerifier.IsIpnEventType("invoice.partial"));
    }

    [Fact]
    public void AnEmptySecretOrAFlatWindowIsRejected()
    {
        Assert.Throws<PayzumSignatureException>(() => new WebhookVerifier(string.Empty));
        Assert.Throws<PayzumSignatureException>(() => new WebhookVerifier("secret", TimeSpan.Zero));
    }

    [Fact]
    public void APayloadWithoutATimestampIsRejectedAsMalformed()
    {
        var verifier = new WebhookVerifier("secret");
        const string body = "{\"payment_status\":\"finished\"}";

        using var hmac = new System.Security.Cryptography.HMACSHA512(
            System.Text.Encoding.UTF8.GetBytes("secret"));
        var signature = Convert.ToHexString(hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(body)))
            .ToLowerInvariant();

        var error = Assert.Throws<PayzumSignatureException>(() =>
            verifier.VerifyPaymentIpn(body, Headers("x-nowpayments-sig", signature), DateTimeOffset.UtcNow));

        Assert.Equal(PayzumSignatureException.MalformedPayload, error.Reason);
    }
}
