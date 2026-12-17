using System.Globalization;
using System.Reflection;
using System.Text;
using SuirenSDK.RDP;

// Record public CLR entry points, parameter names and defaults. Sort ordinally for Windows/Linux CI.
internal static class PublicApi
{
    internal static void Verify()
    {
        using var expected = new StreamReader(typeof(PublicApi).Assembly.GetManifestResourceStream("PublicApi.txt")!);
        if (!StringComparer.Ordinal.Equals(expected.ReadToEnd().ReplaceLineEndings("\n"), Snapshot()))
            throw new Exception("SDK contract changed. Review --print-api against PublicApi.txt.");
        var references = typeof(RdpClient).Assembly.GetReferencedAssemblies();
        McsTests.Check(references.All(name => name.Name is not null &&
            !name.Name.StartsWith("SuirenSDK.",StringComparison.Ordinal) &&
            name.Name is not ("PresentationCore" or "PresentationFramework" or "WindowsBase" or "System.Windows.Forms"
                or "System.Drawing.Common" or "Microsoft.UI.Xaml")),
            "No desktop GUI or independent module assembly dependency");
        McsTests.Check(true, "Public SDK surface matches the reviewed snapshot");
    }

    internal static string Snapshot()
    {
        var text = new StringBuilder();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.DeclaredOnly |
                                   BindingFlags.Instance | BindingFlags.Static;
        foreach (var t in typeof(RdpClient).Assembly.GetExportedTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            text.Append(t.IsAbstract ? "abstract " : "").Append(t.IsSealed ? "sealed " : "")
                .Append(t.FullName).Append(t.BaseType is null ? "" : " : ").Append(t.BaseType).Append('\n');
            foreach (var contract in t.GetInterfaces().Select(i => i.ToString()).Order(StringComparer.Ordinal))
                text.Append("  implements ").Append(contract).Append('\n');
            var members = new List<string>();
            foreach (var member in t.GetMembers(flags))
            {
                if (member is FieldInfo { IsSpecialName: true }) continue;
                if (member is MethodBase method)
                {
                    string args = string.Join(", ", method.GetParameters().Select(p =>
                        p.Name + (p.HasDefaultValue ? "=" + (p.DefaultValue is null ? "default" :
                            Convert.ToString(p.DefaultValue, CultureInfo.InvariantCulture)) : "")));
                    members.Add((method.IsStatic ? "static " : "") + method + " [" + args + "]");
                }
                else if (member is FieldInfo field && field.IsLiteral)
                    members.Add(field.Name + " = " + Convert.ToString(field.GetRawConstantValue(), CultureInfo.InvariantCulture));
                else if (member is PropertyInfo property)
                {
                    bool init = property.SetMethod?.ReturnParameter.GetRequiredCustomModifiers()
                        .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)) == true;
                    members.Add(property + (init ? " init" : ""));
                }
                else members.Add(member.ToString()!);
            }
            foreach (var line in members.Order(StringComparer.Ordinal)) text.Append("  ").Append(line).Append('\n');
        }
        return text.ToString();
    }
}
