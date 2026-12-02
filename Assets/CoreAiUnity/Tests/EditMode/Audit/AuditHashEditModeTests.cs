using CoreAI.Audit;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.Audit
{
    public sealed class AuditHashEditModeTests
    {
        [Test]
        public void Compute_ReturnsDeterministicHash()
        {
            string hash1 = AuditHash.Compute(input: "hello");
            string hash2 = AuditHash.Compute(input: "hello");
            Assert.AreEqual(expected: hash1, actual: hash2);
        }

        [Test]
        public void Compute_Returns64CharHex()
        {
            string hash = AuditHash.Compute(input: "test input");
            Assert.AreEqual(expected: 64, actual: hash.Length);
            Assert.IsTrue(condition: System.Text.RegularExpressions.Regex.IsMatch(input: hash, pattern: "^[0-9a-f]+$"));
        }

        [Test]
        public void Compute_EmptyInput_ReturnsEmpty()
        {
            Assert.AreEqual(expected: "", actual: AuditHash.Compute(input: ""));
            Assert.AreEqual(expected: "", actual: AuditHash.Compute(input: null));
        }

        [Test]
        public void Compute_DifferentInputs_DifferentHashes()
        {
            string hash1 = AuditHash.Compute(input: "alpha");
            string hash2 = AuditHash.Compute(input: "beta");
            Assert.AreNotEqual(expected: hash1, actual: hash2);
        }

        [Test]
        public void Chain_CombinesPrevHashAndJson()
        {
            string h = AuditHash.Chain(prevHash: "prev123", jsonLine: "{\"key\":\"value\"}");
            Assert.AreEqual(expected: 64, actual: h.Length);
        }

        [Test]
        public void Chain_SameInputs_SameResult()
        {
            string h1 = AuditHash.Chain(prevHash: "p", jsonLine: "data");
            string h2 = AuditHash.Chain(prevHash: "p", jsonLine: "data");
            Assert.AreEqual(expected: h1, actual: h2);
        }

        [Test]
        public void Chain_DifferentPrevHash_DifferentResult()
        {
            string h1 = AuditHash.Chain(prevHash: "prev1", jsonLine: "data");
            string h2 = AuditHash.Chain(prevHash: "prev2", jsonLine: "data");
            Assert.AreNotEqual(expected: h1, actual: h2);
        }

        [Test]
        public void HmacChain_SameKeyAndInputs_SameResult()
        {
            string h1 = AuditHash.HmacChain(key: "secret", prevHash: "p", jsonLine: "data");
            string h2 = AuditHash.HmacChain(key: "secret", prevHash: "p", jsonLine: "data");
            Assert.AreEqual(expected: 64, actual: h1.Length);
            Assert.AreEqual(expected: h1, actual: h2);
        }

        [Test]
        public void HmacChain_DifferentKey_DifferentResult()
        {
            string h1 = AuditHash.HmacChain(key: "key-a", prevHash: "p", jsonLine: "data");
            string h2 = AuditHash.HmacChain(key: "key-b", prevHash: "p", jsonLine: "data");
            Assert.AreNotEqual(expected: h1, actual: h2);
        }

        [Test]
        public void HmacChain_DiffersFromUnkeyedChain()
        {
            // WHY: the keyed chain must not be recomputable by a party that only knows the plain
            // algorithm (which is what makes it tamper-evident against the file owner).
            Assert.AreNotEqual(expected: AuditHash.Chain(prevHash: "p", jsonLine: "data"),
                actual: AuditHash.HmacChain(key: "secret", prevHash: "p", jsonLine: "data"));
        }
    }
}
