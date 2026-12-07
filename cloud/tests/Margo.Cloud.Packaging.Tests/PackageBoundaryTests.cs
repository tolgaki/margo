using System.Reflection;
using System.Runtime.Versioning;
using System.Xml.Linq;
using Xunit;

[assembly: SupportedOSPlatform("linux")]

namespace Margo.Cloud.Packaging.Tests;

/// <summary>
/// What a host other than Margo Cloud gets when it references the packages: Margo's agent core, without Agent 365,
/// Entra sign-in, Teams hosting or the one-container-per-manager model.
/// </summary>
public sealed class PackageBoundaryTests
{
    /// <summary>The packaged projects, in dependency order.</summary>
    public static readonly string[] Packages =
    [
        "Margo.Cloud.State.Core", "Margo.Cloud.State.Work", "Margo.Cloud.Core", "Margo.Cloud.WorkIQ", "Margo.Cloud.Guard",
        "Margo.Cloud.Engine", "Margo.Cloud.Orchestrator", "Margo.Cloud.Orchestrator.Azure", "Margo.Cloud.Voice",
    ];

    /// <summary>Packaged separately, for Agent 365 tenant registration only; no core package may reach them.</summary>
    public static readonly string[] RegistrationPackages = ["Margo.Cloud.Hosting", "Margo.Cloud.Auth"];

    /// <summary>Assemblies no package may reach: Margo's own hosting, and the Agent 365 and Entra sign-in SDKs.</summary>
    private static readonly string[] Forbidden =
    [
        "Margo.Cloud.Hosting", "Margo.Cloud.Instance", "Margo.Cloud.Engine.AzureOpenAI", "Margo.Cloud.Auth", "Margo.Cloud.Router",
        "Margo.Cloud.Provisioner", "Margo.Cloud.Host", "Margo.Cloud.StateCli", "Margo.Cloud.State.Probes",
        "Microsoft.Agents.", "Microsoft.Identity.", "Microsoft.IdentityModel.", "Azure.ResourceManager",
    ];

    public static TheoryData<string> PackageNames => [.. Packages];

    /// <summary><paramref name="name"/> is <paramref name="family"/> or one of its sub-assemblies.</summary>
    private static bool IsOrIsUnder(string name, string family) =>
        name == family || name.StartsWith(family + ".", StringComparison.Ordinal);

    private static Assembly Load(string name) => Assembly.Load(new AssemblyName(name));

    /// <summary>Every assembly a package reaches, through its own references and other Margo packages'.</summary>
    private static SortedSet<string> Reached(string package)
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([package]);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!seen.Add(name) || !name.StartsWith("Margo.Cloud.", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var reference in Load(name).GetReferencedAssemblies())
            {
                queue.Enqueue(reference.Name!);
            }
        }

        return seen;
    }

    [Theory]
    [MemberData(nameof(PackageNames))]
    public void A_package_reaches_no_hosting_project_and_no_Agent_365_or_sign_in_SDK(string package)
    {
        var reached = Reached(package);
        Assert.DoesNotContain(reached, name => Forbidden.Any(forbidden => IsOrIsUnder(name, forbidden.TrimEnd('.'))));
        Assert.All(reached.Where(name => name.StartsWith("Margo.Cloud.", StringComparison.Ordinal)), name => Assert.Contains(name, Packages));
    }

    [Fact]
    public void Only_the_voice_broker_and_the_blob_lease_hold_an_Azure_credential_for_their_own_service()
    {
        // The engine's Azure OpenAI client moved to Margo.Cloud.Engine.AzureOpenAI; a host supplies its own IModelClient.
        // Voice Live and the state blob use the service's own credential, never a person's sign-in.
        Assert.Equal(["Margo.Cloud.Orchestrator.Azure", "Margo.Cloud.Voice"], Packages.Where(package => Load(package).GetReferencedAssemblies().Any(reference => reference.Name!.StartsWith("Azure.", StringComparison.Ordinal))));
    }

    [Fact]
    public void Exactly_the_packaged_projects_are_packable()
    {
        var src = Path.Combine(Root(), "cloud", "src");
        var packable = Directory.GetDirectories(src)
            .Select(directory => Path.Combine(directory, Path.GetFileName(directory) + ".csproj"))
            .Where(File.Exists)
            .Where(project => XDocument.Load(project).Descendants("IsPackable").Any(element => element.Value.Trim() == "true"))
            .Select(Path.GetFileNameWithoutExtension)
            .Order(StringComparer.Ordinal);
        Assert.Equal(Packages.Concat(RegistrationPackages).Order(StringComparer.Ordinal), packable);
    }

    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md")) && Directory.Exists(Path.Combine(directory.FullName, "cloud")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("the repository root");
    }
}
