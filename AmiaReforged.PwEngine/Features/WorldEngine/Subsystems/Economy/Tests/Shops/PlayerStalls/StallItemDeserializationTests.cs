using System.Text;
using AmiaReforged.PwEngine.Features.WorldEngine.Subsystems.Economy.Implementation.Shops.PlayerStalls;
using NUnit.Framework;

namespace AmiaReforged.PwEngine.Features.WorldEngine.Subsystems.Economy.Tests.Shops.PlayerStalls;

[TestFixture]
public class StallItemDeserializationTests
{
    [TestCase("{}", 0)]
    [TestCase(" \t\r\n{}", 4)]
    [TestCase("\uFEFF{}", 3)]
    [TestCase("\uFEFF \t{}", 5)]
    [TestCase("[]", 0)]
    [TestCase("UTI V3.2", -1)]
    [TestCase("", -1)]
    public void JsonDetection_RecognizesWhitespaceAndUtf8Bom(string payload, int expectedOffset)
    {
        Assert.That(PlayerStallEventManager.GetItemJsonOffset(Encoding.UTF8.GetBytes(payload)),
            Is.EqualTo(expectedOffset));
    }

    [TestCase("{")]
    [TestCase(" \r\n{not-json}")]
    [TestCase("\uFEFF{\"name\":")]
    [TestCase("[]")]
    [TestCase("[{}]")]
    public void InvalidItemJson_IsRejectedWithoutAnNwnRuntime(string payload)
    {
        int decoderCalls = 0;
        Assert.That(PlayerStallEventManager.DeserializeItem(Encoding.UTF8.GetBytes(payload), null!,
            _ => { decoderCalls++; return null; },
            _ => { decoderCalls++; return null; }), Is.Null);
        Assert.That(decoderCalls, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedJsonRestoration_NeverInvokesBinaryDecoder(bool throws)
    {
        int jsonCalls = 0;
        int binaryCalls = 0;
        Assert.That(PlayerStallEventManager.DeserializeItem("{}"u8.ToArray(), null!,
            _ =>
            {
                jsonCalls++;
                if (throws) throw new InvalidOperationException("Native JSON restoration failed.");
                return null;
            },
            _ => { binaryCalls++; return null; }), Is.Null);
        Assert.That(jsonCalls, Is.EqualTo(1));
        Assert.That(binaryCalls, Is.Zero);
    }

    [Test]
    public void LegacyBinaryRecord_StillUsesBinaryDecoder()
    {
        byte[] data = "UTI V3.2"u8.ToArray();
        int binaryCalls = 0;
        Assert.That(PlayerStallEventManager.DeserializeItem(data, null!,
            _ => throw new AssertionException("Binary item was routed to JSON."),
            payload =>
            {
                Assert.That(payload, Is.SameAs(data));
                binaryCalls++;
                return null;
            }), Is.Null);
        Assert.That(binaryCalls, Is.EqualTo(1));
    }
}
