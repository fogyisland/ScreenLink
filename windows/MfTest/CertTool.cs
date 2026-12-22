using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 生成驱动签名用的**两级证书**（根 CA + 签发者）。
///
/// 用法：MfTest.exe cert &lt;根主题&gt; &lt;签发者主题&gt; &lt;pfx路径&gt; &lt;cer路径&gt; [密码]
///
/// 为什么必须两级（2026-12-03 踩了一整天才搞清楚）
/// ------------------------------------------------
/// 一张自签名证书直接签驱动，内核的代码签名策略会拒：
///   "A certificate's basic constraint extension has not been observed."
///   （其实是"叶子证书不该是 CA"）
/// 而一张 CA=false 的叶子证书又建不出信任链：
///   "file hash could not be found on the system"
///
/// 所以：根证书 CA=true（当信任锚，装进「受信任的根证书颁发机构」），
/// 签发者证书 CA=false + 代码签名 EKU（拿来签 .sys）。
///
/// 另外两个必须的细节：
///   * 基本约束扩展要**标记为 critical**（RFC 5280 对 CA 证书的要求）；
///   * 根证书要有 KeyCertSign，签发者要有 DigitalSignature。
/// </summary>
internal static class CertTool
{
    public static int Run(string[] args)
    {
        if (args.Length < 4)
        {
            Console.WriteLine("用法: MfTest.exe cert <根主题> <签发者主题> <pfx路径> <cer路径> [密码]");
            return 1;
        }

        string caSubject = args[0];
        string leafSubject = args[1];
        string pfxPath = args[2];
        string cerPath = args[3];
        string password = args.Length > 4 ? args[4] : "screenlink";

        try
        {
            // ---- 根证书（CA）----
            using var caRsa = RSA.Create(2048);
            var caReq = new CertificateRequest(
                caSubject, caRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            caReq.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(true, false, 0, true));      // CA=true + critical
            caReq.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));

            using var caCert = caReq.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(3));

            // ---- 签发者证书（叶子，CA=false，代码签名）----
            using var leafRsa = RSA.Create(2048);
            var leafReq = new CertificateRequest(
                leafSubject, leafRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            leafReq.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, true));   // CA=false + critical
            leafReq.CertificateExtensions.Add(
                new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            leafReq.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.3") }, false));

            using var leafNoKey = leafReq.Create(
                caCert, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(3),
                Guid.NewGuid().ToByteArray());

            // ⚠️ Create() 返回的证书**不带私钥** —— 必须重新挂上，
            //    否则导出的 PFX 里没有私钥，signtool 会说
            //    "No certificates were found that met all the given criteria"。
            using var leafCert = leafNoKey.CopyWithPrivateKey(leafRsa);

            // ---- 根证书装进「受信任的根证书颁发机构」----
            using (var rootStore = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
            {
                rootStore.Open(OpenFlags.ReadWrite);
                rootStore.Add(caCert);
            }

            // ---- 叶子证书装进「受信任的发布者」----
            using (var tpStore = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine))
            {
                tpStore.Open(OpenFlags.ReadWrite);
                tpStore.Add(leafCert);
            }

            // ---- 导出 ----
            // ⚠️ PFX 必须同时包含叶子证书和根证书（X509Certificate2Collection），
            //    这样签名产物里自带完整证书链；同时导出根证书 .cer 给目标机信任。
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pfxPath))!);
            var pfxCollection = new X509Certificate2Collection { leafCert, caCert };
            File.WriteAllBytes(pfxPath, pfxCollection.Export(X509ContentType.Pfx, password)!);
            File.WriteAllBytes(cerPath, caCert.Export(X509ContentType.Cert));

            Console.WriteLine($"  根证书      : {caCert.Subject}");
            Console.WriteLine($"    thumb={caCert.Thumbprint}  CA=true（已装进受信任根）");
            Console.WriteLine($"  签发者证书  : {leafCert.Subject}");
            Console.WriteLine($"    thumb={leafCert.Thumbprint}  EKU=代码签名");
            Console.WriteLine($"  PFX: {pfxPath}");
            Console.WriteLine($"  CER: {cerPath}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("生成证书失败: " + ex.Message);
            return 1;
        }
    }
}
