# WebView2Loader.dll

Microsoft's loader for the WebView2 Runtime, unchanged and signed by Microsoft: `runtimes/win-x64/native/WebView2Loader.dll` from
the NuGet package [Microsoft.Web.WebView2 1.0.3800.47](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3800.47), the
version the `webview2-com` crate is made from. Its license is in `LICENSE.txt`.

SHA-256: `86545b66cdb0603bc26b626fb9ad610cb6e71f28d468f5ea66df23b03dda96d5`

The companion is one file, so it carries this library and its license and writes them into the window's folder. Take both from the
same package when `webview2-com` changes its version.
