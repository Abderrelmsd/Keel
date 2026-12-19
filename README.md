# Keel

Infrastructure components on [Pulumi](https://www.pulumi.com/) (C#), secure by default. AWS first. A component takes plain inputs (zones, sizes, host names), so other providers can be added beside it later.

## Install

```
dotnet add package abderrelmsd.Keel
```

Use it from a Pulumi C# program (`Pulumi.Deployment.RunAsync`).

## Components (`Keel.Aws`)

| Component | What it builds | Defaults that matter |
| --- | --- | --- |
| `Network` | A VPC with a public and a private /20 subnet per zone, an internet gateway, NAT and the S3 gateway endpoint | No subnet gives public addresses; one NAT gateway (`NatGateways` for one per zone) |
| `PostgresCluster` | Aurora PostgreSQL Serverless v2 (pgvector included) | Encrypted (`KmsKeyArn` for a customer-managed key, needed to copy backups to another account), never public, IAM database authentication, master password generated and kept by AWS in Secrets Manager, only the client security groups admitted; `MinCapacity = 0` pauses after `SecondsUntilAutoPause`; `Protect` keeps deletion protection and a final snapshot |
| `PublicLoadBalancer` | An application load balancer; `Route(name, hosts, port, healthPath)` adds a target group by host name | Only Cloudflare's ranges admitted (`Cloudflare.Ipv4`/`Ipv6`, overridable), HTTPS with TLS 1.2+ (`ELBSecurityPolicy-TLS13-1-2-2021-06`), HTTP redirects, invalid headers dropped, unknown hosts get 404 |
| `ContainerCluster` | An ECS cluster (Fargate and Fargate Spot), a private DNS namespace, a log group and the execution role | The execution role reads Parameter Store only under `ParameterPath` |
| `ContainerTask` | A Fargate task definition with its own task role | ARM64; plain settings in `Environment`, secrets as Parameter Store references in `Parameters`; the task role gets only `TaskPolicy` |
| `ContainerService` | A Fargate service for a task, optionally behind the load balancer or under a discovery name | Private subnets, no public address, its port only from `AllowFromSecurityGroupIds`, rolling deployments that roll back on failure, no `execute-command` |
| `ContainerRegistry` | An ECR repository | Immutable tags, scan on push, the newest 30 images kept |
| `Bucket` | An S3 bucket (`region` for one outside the stack's region); `ReplicateTo(other)` replicates new objects and deletions to a bucket in another region | Public access blocked, owner-enforced, encrypted, versioned, TLS required; the replication role writes only the replica |
| `RedisCache` | An ElastiCache (Redis or Valkey) replication group | Private subnets, encrypted at rest and in transit (clients use TLS), only the client security groups admitted; `Nodes = 2` or more fails over across zones |
| `BackupPlan` | AWS Backup for the named resources | Vault with a customer-managed key, daily backup kept 35 days, optional copy to a vault in another account (`CopyToVaultArn`), failed backups, copies and restores notified |
| `Alarms` | An alarm topic with e-mail subscribers; `Metric(...)` adds a CloudWatch alarm, `Uptime(name, host, path)` an external HTTPS check | Notifies on alarm and recovery; uptime checks run from several regions every 30 s and alarm in us-east-1 (where their metrics live); AWS Backup may publish to the topic |
| `DataKey` | A customer-managed KMS key for stored data (a database, a backup vault) | Yearly rotation, 30-day deletion window; `ShareWithAccounts` lets a backup account use it (needed for cross-account copies) but not manage it |
| `RootKey` | One customer-managed KMS key that wraps the application's own root key | Yearly rotation, 30-day deletion window |
| `GitHubDeployRole` | The role GitHub Actions assumes through OIDC | Only the named repository's named branches or environments (no wildcards); one-hour sessions; no stored keys |

`Cidr.Subnet(block, n)` gives the n-th /20 of a block; `Policies` writes IAM documents.

## Roles and deployments

Every role Keel creates sits under the IAM path `/keel/` (`Roles.Path`), so a deploy role can be allowed to manage those roles and no others.

The deploy role itself sits under `/keel-deploy/` (`Roles.DeployPath`), so a deployment can't change the role it runs as. Create it from a separate stack that a person runs, never from the stack CI deploys.

Keep production in its own AWS account: a deploy role that manages roles can grant a task anything in its account.

## Example

```csharp
var network = new Network("staging", new NetworkArgs { Zones = ["eu-central-1a", "eu-central-1b"], Region = "eu-central-1" });
var front = new PublicLoadBalancer("staging", new PublicLoadBalancerArgs
{
    VpcId = network.VpcId, SubnetIds = network.PublicSubnetIds, CertificateArn = certificateArn,
});
var cluster = new ContainerCluster("staging", new ContainerClusterArgs
{
    VpcId = network.VpcId, DiscoveryDomain = "staging.internal", ParameterPath = "/app/staging/",
});
var api = new ContainerTask("api", new ContainerTaskArgs { Cluster = cluster, Image = image, Port = 8080 });
_ = new ContainerService("api", new ContainerServiceArgs
{
    Task = api, VpcId = network.VpcId, SubnetIds = network.PrivateSubnetIds,
    AllowFromSecurityGroupIds = [front.SecurityGroupId],
    TargetGroupArn = front.Route("api", ["api.staging.example.com"], 8080, "/health"),
});
```

## No secrets in the stack

Nothing here takes a password or key as input:
- The database master password is generated and kept by AWS.
- Containers read their bootstrap settings from Parameter Store when they start.
- CI deploys through OIDC.

The few infrastructure secrets left (a DNS provider token, for example) belong in the stack's own secrets provider.

## Tests

The components run on Pulumi's mock engine, and the tests check the defaults above on the resources they ask for.
