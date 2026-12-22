using System.Text;
using ALDevToolbox.Services.Gateways;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.Gateways;

/// <summary>
/// Reading a licence file's expiry date (Mads, 2026-12-22). The file's layout isn't
/// documented, so the reader is best effort; these pin what it does read and that
/// anything else reads as unknown rather than as a wrong date.
/// </summary>
public sealed class TestLicenceExpiryTests
{
    [Theory]
    [InlineData("<License><ExpirationDate>2027-03-31</ExpirationDate></License>")]
    [InlineData("<License>\n  <expirationDate>\n 2027-03-31T00:00:00Z \n</expirationDate>\n</License>")]
    [InlineData("<License ExpirationDate=\"2027-03-31\" />")]
    [InlineData("<b:License><b:ExpiryDate>31-03-2027</b:ExpiryDate></b:License>")]
    public void An_expiry_element_or_attribute_is_read(string text)
    {
        TestLicenceExpiry.TryRead(Encoding.UTF8.GetBytes(text)).Should().Be(new DateOnly(2027, 3, 31));
    }

    [Fact]
    public void A_labelled_line_like_the_licence_printout_is_read()
    {
        var text = "Licensed to       : CRONUS A/S\r\nExpiration Date   : 2027-03-31\r\n";

        TestLicenceExpiry.TryRead(Encoding.UTF8.GetBytes(text)).Should().Be(new DateOnly(2027, 3, 31));
    }

    [Fact]
    public void A_binary_file_reads_as_unknown()
    {
        var bytes = new byte[4096];
        new Random(42).NextBytes(bytes);

        TestLicenceExpiry.TryRead(bytes).Should().BeNull();
    }

    [Theory]
    [InlineData("<License><Licensee>CRONUS A/S</Licensee></License>")]
    [InlineData("<License><ExpirationDate>soon</ExpirationDate></License>")]
    [InlineData("")]
    public void A_file_without_a_readable_date_reads_as_unknown(string text)
    {
        TestLicenceExpiry.TryRead(Encoding.UTF8.GetBytes(text)).Should().BeNull();
    }
}
