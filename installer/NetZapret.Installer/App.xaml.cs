using System.Net;
using System.Windows;

namespace NetZapret.Installer
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // В .NET Framework 4.8 по умолчанию лимит всего 2 соединения на хост,
            // что затормозило бы 4-поточную закачку по Range.
            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.Expect100Continue = false;

            // Включаем TLS 1.2 и TLS 1.3 (12288) для GitHub на Windows 10/11.
            try
            {
                ServicePointManager.SecurityProtocol =
                    SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            }
            catch
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            }

            base.OnStartup(e);
        }
    }
}
