using System.Globalization;
using SuirenSDK.RDP;

internal static class CertificatePrompt
{
    internal static RdpClientOptions Configure(RdpClientOptions options, StageOutput progress, bool strict) =>
        strict ? options with { OnSelfSignedCertificate = null, OnRevocationUnavailable = null } :
        options with
        {
            OnSelfSignedCertificate = (warning, token) =>
            {
                progress.Mark(CliStage.SelfSignedWarning);
                if (warning.NameMismatch) progress.Mark(CliStage.NameMismatch);
                var choice = CertificatePrompt.Ask(warning, token);
                if (choice == RdpCertificateDecision.ContinueOnce) progress.Mark(CliStage.ContinueOnce);
                return choice;
            },
            OnRevocationUnavailable = (warning, token) =>
            {
                progress.Mark(CliStage.RevocationWarning);
                var choice = CertificatePrompt.Ask(warning, token);
                if (choice == RdpCertificateDecision.ContinueOnce) progress.Mark(CliStage.ContinueOnce);
                return choice;
            }
        };

    internal static RdpCertificateDecision Ask(RdpRevocationWarning warning, CancellationToken token) =>
        Ask(() => WriteWarning(Console.Out, warning), token);

    internal static RdpCertificateDecision Ask(RdpSelfSignedWarning warning, CancellationToken token) =>
        Ask(() => WriteSelfSignedWarning(Console.Out, warning), token);

    private static RdpCertificateDecision Ask(Action show, CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || token.IsCancellationRequested)
            return RdpCertificateDecision.Cancel;

        // Discard any type-ahead left over from the sign-in prompts.
        while (Console.KeyAvailable)
        {
            token.ThrowIfCancellationRequested();
            Console.ReadKey(intercept: true);
        }
        show();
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

    internal static void WriteSelfSignedWarning(TextWriter output, RdpSelfSignedWarning warning)
    {
        output.WriteLine();
        output.WriteLine("接続先は自己署名証明書を使用しています。接続先の身元を確認できません。");
        output.WriteLine($"接続先     {Display(warning.Host)}  (TCP {warning.Port})");
        string name = string.IsNullOrWhiteSpace(warning.CertificateName) ? "（不明）" : Display(warning.CertificateName);
        output.WriteLine($"証明書の名前 {name}");
        if (warning.NameMismatch)
            output.WriteLine("警告：接続先の名前も証明書と一致しません。");
        output.WriteLine($"有効期限   {warning.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        output.WriteLine($"SHA-256    {warning.Sha256Fingerprint}");
        output.WriteLine("別の信頼できる経路で指紋を照合してください。偽の接続先に資格情報を渡すおそれがあります。");
        WriteChoice(output);
    }

    internal static void WriteWarning(TextWriter output, RdpRevocationWarning warning)
    {
        output.WriteLine();
        output.WriteLine("接続先の証明書が失効しているか確認できません。");
        output.WriteLine($"接続先   {Display(warning.Host)}  (TCP {warning.Port})");
        output.WriteLine($"発行者   {Display(warning.Issuer)}");
        output.WriteLine($"有効期限 {warning.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        output.WriteLine($"SHA-256  {warning.Sha256Fingerprint}");
        output.WriteLine("続行すると、失効済みの証明書を使う相手に資格情報を渡すおそれがあります。");
        WriteChoice(output);
    }

    private static void WriteChoice(TextWriter output)
    {
        output.Write("今回だけ接続を続けますか？ [Y] 続行 / [N・Enter] キャンセル  ");
        output.Flush();
    }

    private static string Display(string value) => new(value.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? '?' : c).ToArray());
}
