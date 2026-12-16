using System.Globalization;
using SuirenSDK.RDP;

internal static class CertificatePrompt
{
    internal static RdpCertificateDecision Ask(RdpRevocationWarning warning, CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || token.IsCancellationRequested)
            return RdpCertificateDecision.Cancel;

        // Discard any type-ahead left over from the sign-in prompts.
        while (Console.KeyAvailable)
        {
            token.ThrowIfCancellationRequested();
            Console.ReadKey(intercept: true);
        }
        WriteWarning(Console.Out, warning);
        while (!token.IsCancellationRequested)
        {
            if (!Console.KeyAvailable) { Thread.Sleep(25); continue; }
            var key = Console.ReadKey(intercept: true);
            Console.WriteLine();
            return Choice(key.KeyChar);
        }
        return RdpCertificateDecision.Cancel;
    }

    internal static RdpCertificateDecision Choice(char input) =>
        input is 'y' or 'Y' ? RdpCertificateDecision.ContinueOnce : RdpCertificateDecision.Cancel;

    internal static void WriteWarning(TextWriter output, RdpRevocationWarning warning)
    {
        output.WriteLine();
        output.WriteLine("接続先の証明書が失効しているか確認できません。");
        output.WriteLine($"接続先   {Display(warning.Host)}  (TCP {warning.Port})");
        output.WriteLine($"発行者   {Display(warning.Issuer)}");
        output.WriteLine($"有効期限 {warning.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        output.WriteLine($"SHA-256  {warning.Sha256Fingerprint}");
        output.WriteLine("続行すると、失効済みの証明書を使う相手に資格情報を渡すおそれがあります。");
        output.Write("今回だけ接続を続けますか？ [Y] 続行 / [N・Enter] キャンセル  ");
        output.Flush();
    }

    private static string Display(string value) => new(value.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? '?' : c).ToArray());
}
