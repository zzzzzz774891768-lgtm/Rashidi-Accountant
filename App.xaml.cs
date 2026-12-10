using System.Net;
using System.Windows;

namespace Rashidi.Accountant.Windows
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Windows 7 SP1 may not negotiate TLS 1.2 by default. Set protocols before any Firebase HTTP client is created.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            ServicePointManager.Expect100Continue = false;
            base.OnStartup(e);
        }
    }
}
