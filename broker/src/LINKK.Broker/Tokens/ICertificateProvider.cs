using System.Security.Cryptography.X509Certificates;

namespace LINKK.Broker.Tokens;

public interface ICertificateProvider
{
    X509Certificate2 Get();
}
