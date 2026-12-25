using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SampleApp
{
    public static class SampleCertificate
    {
        /// <summary>
        /// Creates a certificate for "localhost" that nobody has signed. It lets the examples run without any setup,
        /// a server that is reachable for others needs a certificate of a certificate authority.
        /// </summary>
        public static X509Certificate2 Create()
        {
            using var rsa = RSA.Create(2048);

            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());

            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

            // a certificate that is used by a server needs a private key that the operating system can use, exporting and loading gives it one
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
        }
    }
}
