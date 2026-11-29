using System.Text.Json;
using Pulumi;
using Ecr = Pulumi.Aws.Ecr;

namespace Keel.Aws;

/// <summary>
/// An image repository: tags immutable (a deployed tag always means the same image), images scanned on push, and only the
/// newest <paramref name="keep"/> kept.
/// </summary>
public sealed class ContainerRegistry : ComponentResource
{
    public ContainerRegistry(string name, int keep = 30, ComponentResourceOptions? options = null)
        : base("keel:aws:ContainerRegistry", name, options)
    {
        var child = new CustomResourceOptions { Parent = this };
        var repository = new Ecr.Repository(name, new Ecr.RepositoryArgs
        {
            Name = name,
            ImageTagMutability = "IMMUTABLE",
            ImageScanningConfiguration = new Ecr.Inputs.RepositoryImageScanningConfigurationArgs { ScanOnPush = true },
            EncryptionConfigurations = { new Ecr.Inputs.RepositoryEncryptionConfigurationArgs { EncryptionType = "AES256" } },
            Tags = Tags.Named(name),
        }, child);
        _ = new Ecr.LifecyclePolicy(name, new Ecr.LifecyclePolicyArgs
        {
            Repository = repository.Name,
            Policy = JsonSerializer.Serialize(new
            {
                rules = new[]
                {
                    new
                    {
                        rulePriority = 1,
                        description = $"Keep the newest {keep} images",
                        selection = new { tagStatus = "any", countType = "imageCountMoreThan", countNumber = keep },
                        action = new { type = "expire" },
                    },
                },
            }),
        }, child);

        RepositoryUrl = repository.RepositoryUrl;
        Arn = repository.Arn;
        RegisterOutputs(new Dictionary<string, object?> { ["repositoryUrl"] = RepositoryUrl });
    }

    public Output<string> RepositoryUrl { get; }

    public Output<string> Arn { get; }
}
