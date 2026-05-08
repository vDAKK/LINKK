// Phase 0 stub. Phase 1 implementation:
//   - Interactive sign-in via DeviceCode or InteractiveBrowserCredential (Azure.Identity)
//   - Create app registration via Microsoft.Graph (POST /applications)
//   - Generate self-signed cert (System.Security.Cryptography.X509Certificates) and upload as keyCredentials
//   - Add Sites.FullControl.All / User.Read.All / Group.Read.All / TermStore.ReadWrite.All
//   - Output the admin-consent deeplink for the tenant

Console.WriteLine("LINKK AppRegistration.Provisioner — Phase 0 stub");
Console.WriteLine("Phase 1 will create an Entra ID app registration with the required permissions and a self-signed certificate.");
return 0;
