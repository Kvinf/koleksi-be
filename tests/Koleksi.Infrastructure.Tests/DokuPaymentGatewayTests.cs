using System.Text;
using Koleksi.Application.Abstractions;
using Koleksi.Infrastructure.Payments;
using Shouldly;

namespace Koleksi.Infrastructure.Tests;

/// <summary>DOKU's signature scheme and the notification status mapping.</summary>
public sealed class DokuPaymentGatewayTests
{
    private static readonly byte[] Secret = "SK-test-secret"u8.ToArray();
    private const string ClientId = "BRN-0000-0000000000000";
    private const string Target = PaymentGateway.NotificationPath;
    private const string Body = """{"order":{"invoice_number":"KLK-7F3A21","amount":250000},"transaction":{"status":"SUCCESS"}}""";
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 3, 0, 0, TimeSpan.Zero);

    private static string SignedHeader(string body, string requestId, string timestamp, string target = Target) =>
        DokuSignature.Sign(
            Secret,
            DokuSignature.Component(ClientId, requestId, timestamp, target, DokuSignature.Digest(Encoding.UTF8.GetBytes(body))));

    [Fact]
    public void Component_is_five_lines_with_no_trailing_newline()
    {
        var text = DokuSignature.Component("C", "R", "T", "/p", "D");

        text.ShouldBe("Client-Id:C\nRequest-Id:R\nRequest-Timestamp:T\nRequest-Target:/p\nDigest:D");
    }

    [Fact]
    public void A_get_component_has_no_digest_line()
    {
        DokuSignature.Component("C", "R", "T", "/p", null).ShouldBe("Client-Id:C\nRequest-Id:R\nRequest-Timestamp:T\nRequest-Target:/p");
    }

    [Fact]
    public void Timestamp_is_utc_without_fractions()
    {
        DokuSignature.Timestamp(new DateTimeOffset(2020, 8, 11, 15, 45, 42, 999, TimeSpan.FromHours(7)))
            .ShouldBe("2020-08-11T08:45:42Z");
    }

    [Fact]
    public void A_correctly_signed_notification_verifies()
    {
        var ts = DokuSignature.Timestamp(Now);
        var sig = SignedHeader(Body, "req-1", ts);

        DokuSignature.IsAuthentic(Secret, ClientId, "req-1", ts, Target, Body, sig, Now).ShouldBeTrue();
    }

    [Fact]
    public void A_tampered_body_does_not_verify()
    {
        var ts = DokuSignature.Timestamp(Now);
        var sig = SignedHeader(Body, "req-1", ts);

        DokuSignature.IsAuthentic(Secret, ClientId, "req-1", ts, Target, Body.Replace("250000", "1"), sig, Now).ShouldBeFalse();
    }

    [Fact]
    public void A_different_key_or_target_does_not_verify()
    {
        var ts = DokuSignature.Timestamp(Now);
        var sig = SignedHeader(Body, "req-1", ts);

        DokuSignature.IsAuthentic("other"u8.ToArray(), ClientId, "req-1", ts, Target, Body, sig, Now).ShouldBeFalse();
        DokuSignature.IsAuthentic(Secret, ClientId, "req-1", ts, "/elsewhere", Body, sig, Now).ShouldBeFalse();
    }

    [Fact]
    public void A_stale_timestamp_is_refused_even_when_the_signature_is_valid()
    {
        var ts = DokuSignature.Timestamp(Now.AddHours(-14));
        var sig = SignedHeader(Body, "req-1", ts);

        DokuSignature.IsAuthentic(Secret, ClientId, "req-1", ts, Target, Body, sig, Now).ShouldBeFalse();
    }

    [Fact]
    public void DOKUs_last_retry_twelve_hours_on_still_verifies()
    {
        var ts = DokuSignature.Timestamp(Now.AddHours(-12).AddMinutes(-30));
        var sig = SignedHeader(Body, "req-1", ts);

        DokuSignature.IsAuthentic(Secret, ClientId, "req-1", ts, Target, Body, sig, Now).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-prefixed")]
    [InlineData("HMACSHA256=%%%not-base64")]
    public void Missing_or_malformed_signatures_do_not_verify(string? header)
    {
        var ts = DokuSignature.Timestamp(Now);

        DokuSignature.IsAuthentic(Secret, ClientId, "req-1", ts, Target, Body, header, Now).ShouldBeFalse();
    }

    [Fact]
    public void Every_attempt_gets_its_own_invoice_number_that_still_names_the_order()
    {
        var first = PaymentGateway.InvoiceFor("KLK-2ZC9RG3C", Now);
        var later = PaymentGateway.InvoiceFor("KLK-2ZC9RG3C", Now.AddSeconds(90));

        first.ShouldNotBe(later);
        first.ShouldBe($"KLK-2ZC9RG3C-T{Now.ToUnixTimeSeconds()}");
        first.Length.ShouldBeLessThanOrEqualTo(30, "DOKU allows 30 characters when cards are enabled");
        first.ShouldMatch("^[A-Za-z0-9-]+$");
        PaymentGateway.OrderNumberFrom(first).ShouldBe("KLK-2ZC9RG3C");
        PaymentGateway.OrderNumberFrom(later).ShouldBe("KLK-2ZC9RG3C");
    }

    [Theory]
    [InlineData("https://x.test/checkout/selesai", "https://x.test/checkout/selesai?order=KLK-2ZC9RG3C")]
    [InlineData("https://x.test/checkout/selesai?a=1", "https://x.test/checkout/selesai?a=1&order=KLK-2ZC9RG3C")]
    public void The_return_url_names_the_order_the_buyer_paid_for(string configured, string expected)
    {
        PaymentGateway.ReturnUrlFor(configured, "KLK-2ZC9RG3C").ShouldBe(expected);
    }

    [Theory]
    [InlineData("KLK-2ZC9RG3C", "KLK-2ZC9RG3C")]
    [InlineData("KLK-2ZC9RG3C-T1794816000", "KLK-2ZC9RG3C")]
    [InlineData("KLK-2ZC9RG3C-TABC", "KLK-2ZC9RG3C-TABC")]
    [InlineData("KLK-T1234567", "KLK-T1234567")]
    public void An_invoice_number_is_only_cut_at_a_genuine_attempt_suffix(string invoice, string expected)
    {
        PaymentGateway.OrderNumberFrom(invoice).ShouldBe(expected);
    }

    [Theory]
    [InlineData("SUCCESS", PaymentStatus.Settled)]
    [InlineData("success", PaymentStatus.Settled)]
    [InlineData("PENDING", PaymentStatus.Pending)]
    [InlineData("EXPIRED", PaymentStatus.Expired)]
    [InlineData("FAILED", PaymentStatus.Failed)]
    [InlineData("REFUNDED", PaymentStatus.Failed)]
    [InlineData("SOMETHING_NEW", PaymentStatus.Failed)]
    [InlineData(null, PaymentStatus.Failed)]
    public void Only_success_is_ever_treated_as_paid(string? status, PaymentStatus expected)
    {
        PaymentGateway.MapStatus(status).ShouldBe(expected);
    }
}
