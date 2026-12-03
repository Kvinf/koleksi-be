using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Shouldly;

namespace Koleksi.Domain.Tests;

/// <summary>A shipment whose courier was booked for the seller has no label photo, but its waybill is held to the same rules.</summary>
public sealed class BookedShipmentTests
{
    [Fact]
    public void A_booked_shipment_has_the_packed_photo_and_a_normalised_waybill_but_no_label_photo()
    {
        var shipment = Shipment.CreateBooked("jne", " bk0000000001 ", "shipping/packed.jpg", new DateOnly(2026, 1, 5));

        shipment.TrackingNumber.ShouldBe("BK0000000001");
        shipment.PackedParcelPhotoKey.ShouldBe("shipping/packed.jpg");
        shipment.TrackingLabelPhotoKey.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("SHORT")]
    public void A_booked_shipment_still_refuses_a_waybill_that_is_too_short(string waybill)
    {
        var failure = Should.Throw<DomainException>(
            () => Shipment.CreateBooked("jne", waybill, "shipping/packed.jpg", new DateOnly(2026, 1, 5)));
        failure.Code.ShouldBe("shipment.tracking_too_short");
    }

    [Fact]
    public void A_typed_waybill_shipment_still_demands_a_label_photo()
    {
        Should.Throw<ArgumentException>(
            () => Shipment.Create("jne", "JNE12345678", "shipping/packed.jpg", " ", new DateOnly(2026, 1, 5)));
    }
}
