using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Storages
{
    public class CertificateStorageReaderTests
    {
        [Fact]
        public async Task TryReadAsyncReturnsFalseForMissingCertificate()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string missingDirectory = Path.Combine(Path.GetTempPath(), "FeatureLoomCertificateStorageReaderTests", Guid.NewGuid().ToString("N"));
            var reader = new CertificateStorageReader("certificate", new CertificateStorageReader.Config() { basePath = missingDirectory });

            var (success, certificate) = await reader.TryReadAsync<X509Certificate2>("missing");

            Assert.False(success);
            Assert.Null(certificate);
            Assert.False(reader.Exists("missing"));
        }
    }
}
