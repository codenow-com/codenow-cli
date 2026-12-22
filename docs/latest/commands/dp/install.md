# Install Command

Installs the Data Plane Update Controller (the Controller-managed model) from a
JSON configuration file. The command is non-interactive and separate from
`cn dp bootstrap`, which keeps installing the operator-managed model unchanged.

## Table of Contents

- [Usage](#usage)
- [What It Does](#what-it-does)
- [Configuration](#configuration)
- [Reruns, token replacement and recovery](#reruns-token-replacement-and-recovery)
- [Existing resources and conflicts](#existing-resources-and-conflicts)
- [Operator-managed installations](#operator-managed-installations)
- [Dashboard limitation](#dashboard-limitation)
- [Inspect the installation](#inspect-the-installation)
- [Required permissions](#required-permissions)
- [Prerequisites and proxy](#prerequisites-and-proxy)

## Usage

```bash
cn dp install --config cn-data-plane-install.json
cn dp install --config cn-data-plane-install.json --recover
```

| Flag | Description |
|------|-------------|
| `--config <path>` | Installation configuration. Required. |
| `--recover` | Behaves as an ordinary rerun, but patches the existing CronJob image back to `<registry>/codenow/data-plane-update-controller:latest` with `imagePullPolicy: Always`. It changes only the CronJob image. Use it only after the previous Controller run is confirmed stopped; the CLI does not check that. |

## What It Does

The command validates the configuration, checks for conflicting resources and
operator-managed installations, and then creates the Controller prerequisites
(namespace, installation identity, configuration, authorization and registry
Secrets, ServiceAccount and RBAC). It creates the CronJob
`cn-dp-update-controller` last, with schedule `*/5 * * * *`.

The command does not contact the Control Plane or the registry, does not
resolve image versions and does not start an extra Job. CLI success proves only
the Controller setup. Binding the installation to the prepared Control Plane
record and deploying the Data Plane happen asynchronously through scheduled
Controller runs; image pull and start failures show up in Job and Pod status.

## Configuration

The schema is published as `schemas/cn-data-plane-install.schema.json`
(JSON Schema Draft 2020-12). Unknown properties are rejected.

```json
{
  "controlPlaneUrl": "https://cloud.codenow.com",
  "authorizationToken": "<token of the prepared Control Plane record>",
  "containerRegistry": { "username": "<user>", "password": "<password>" },
  "containerRegistryHostname": "registry.example:5000",
  "namespaceName": "cn-data-plane-system",
  "httpProxy": { "hostname": "proxy.corp", "port": 3128, "noProxyHostnames": "localhost,.svc" }
}
```

| Property | Required | Description |
|----------|----------|-------------|
| `controlPlaneUrl` | yes | Absolute HTTPS URL without user information, query or fragment. HTTP is rejected. |
| `authorizationToken` | yes | Opaque token of the prepared Control Plane registration record. Not validated by the CLI. |
| `imagePullSecret` or `containerRegistry` | exactly one | Name of an existing `kubernetes.io/dockerconfigjson` Secret in the namespace (it needs the key `.dockerconfigjson`; it is never changed), or `username`/`password` from which the CLI creates `cn-system-image-pull-secret`. |
| `containerRegistryHostname` | no | DNS name, IPv4 or bracketed IPv6 address with an optional port 1-65535. Default for a new installation: `codenow-codenow-releases.jfrog.io`. A rerun keeps the stored value when omitted. |
| `namespaceName` | no | Lowercase DNS label, at most 63 characters. Default `cn-data-plane-system`. An existing namespace is reused. |
| `httpProxy` | no | `hostname` (no scheme or port), `port` 1-65535, optional comma-separated `noProxyHostnames`. Only an HTTP proxy without authentication is supported; proxy credentials cannot be supplied. |

Invalid input fails with an error before any cluster change. Error messages do
not contain secret values.

## Reruns, token replacement and recovery

An ordinary rerun keeps the installation UUID (`cn-dp-identity`) and the
CronJob image, and writes the Controller configuration from the current input:
an omitted `httpProxy` removes a stored one, an omitted
`containerRegistryHostname` keeps the stored one.

When `containerRegistryHostname` differs from the registry host (with optional
port) of the image in the existing CronJob, the CLI replaces only that host and
port, keeps the repository and the digest or tag, and patches the image and
`imagePullSecrets` of the CronJob together. The same digest must be available
in the new registry. An omitted or equal hostname keeps the image.

The Controller configuration also holds `installationRevision`, a SHA-256 over
the effective registry, the pull Secret name and its `resourceVersion`, and the
proxy settings. It changes with a different registry, pull Secret, registry
credentials or proxy, and when you rotate the credentials in your own pull
Secret and rerun the command. It stays the same on an identical rerun and when
only the token or the Control Plane URL changes. No credential and no hash of
one is stored.

To replace the authorization token, rerun with the new `authorizationToken`
issued for the same Control Plane record. The CLI updates only the `token` key
of Secret `cn-dp-authorization`; the next scheduled Controller run uses it.

`--recover` is for a Controller image that cannot start; see the flag table.
It never resets the UUID, the deployment status, the Pulumi state or its
passphrase.

## Existing resources and conflicts

The command reads every fixed-name object before it changes anything. An object
is the installation's own when it carries `app.kubernetes.io/managed-by: cn-cli`
and `app.kubernetes.io/instance` equal to the UUID in `cn-dp-identity`. Any
other object with a fixed name, a missing or invalid UUID, a RoleBinding or
ClusterRoleBinding that references another role or binds another namespace's
ServiceAccount, or an image pull Secret of the wrong type stops the command
with an error that names the kind, name and reason. Nothing is adopted.

Cluster-scoped objects have fixed names, so one cluster holds one installation;
a second installation in another namespace is reported as a collision.

To keep the registration identity after a restore, restore the original
`cn-dp-identity` ConfigMap from backup. A clone into another cluster needs a
distinct prepared Control Plane record with its own token.

## Operator-managed installations

If the target namespace holds an operator-managed installation (Deployment
`cn-pulumi-controller-manager`, Pulumi Stack `cn-data-plane` or Secret
`cn-data-plane-config`), the command stops before any change. Migration from the
operator model is a separate workflow that is not part of this command.

## Dashboard limitation

`cn dp dashboard` supports only operator-managed installations. When the
targeted namespace (`--namespace-name`, default `cn-data-plane-system`) holds a
Controller-managed installation, the dashboard exits with a nonzero code and
prints the `kubectl` commands below.

## Inspect the installation

Replace `<ns>` with the installation namespace.

```bash
kubectl get cronjob cn-dp-update-controller -n <ns>
kubectl get jobs -n <ns> -l app.kubernetes.io/name=cn-dp-update-controller
kubectl get jobs -n <ns> -l app.kubernetes.io/name=cn-dp-deployer
kubectl get pods -n <ns> -l app.kubernetes.io/part-of=codenow-data-plane
kubectl logs -n <ns> -l app.kubernetes.io/name=cn-dp-update-controller --tail=200
kubectl logs -n <ns> -l app.kubernetes.io/name=cn-dp-deployer --tail=200
```

## Required permissions

The kubeconfig identity needs the following permissions for an installation or a
rerun.

| API group | Resource | Verbs | Scope |
|---|---|---|---|
| core (`""`) | `namespaces` | `get`, `create` | Cluster |
| core (`""`) | `serviceaccounts`, `configmaps`, `secrets` | `get`, `create`, `patch` | Target namespace |
| `batch` | `cronjobs` | `get`, `create`, `patch` | Target namespace |
| `rbac.authorization.k8s.io` | `roles`, `rolebindings` | `get`, `create`, `patch` | Target namespace |
| `rbac.authorization.k8s.io` | `clusterroles`, `clusterrolebindings` | `get`, `create`, `patch` | Cluster |

- The identity must already hold every permission the Controller roles grant,
  or have administrator-granted `escalate` on the specific roles it manages and
  `bind` on the specific roles it assigns. The CLI never grants these overrides
  to itself. `escalate` restricted by role name does not limit the permissions
  placed inside those roles.
- An existing pull Secret needs only `get`. `get` and `patch` can be restricted
  to the known Secret names; `create` cannot use `resourceNames`.
- The command needs no deletion, PVC, Job creation, Pod log, list or watch
  permission.

### Additional read permissions of operator detection

Before any change the command reads, in the target namespace only:

| API group | Resource | Name | Verb |
|---|---|---|---|
| `apps` | `deployments` | `cn-pulumi-controller-manager` | `get` |
| `pulumi.com` | `stacks` | `cn-data-plane` | `get` |
| core (`""`) | `secrets` | `cn-data-plane-config` | `get` |

A missing Stacks CRD is treated as "no operator installation". A denied read
stops the command before any change. The dashboard model check needs only
`get` on CronJob `cn-dp-update-controller` and ConfigMap `cn-dp-identity` in the
targeted namespace; if it is denied, the legacy dashboard runs.

### Permissions granted to the Controller

The Installer grants the Controller the operational permissions of its access
matrix in the installation namespace, cluster-scoped Deployer RBAC provisioning
(`get`, `patch` on `cn-dp-deployer`, `create`) and every rule of the packaged
Deployer RBAC profile. The CLI embeds a copy of that profile, taken from Data
Plane version 2.16.0, commit 8814a7bb. A later profile change reaches an
installation through a rerun with a CLI that carries the new profile.

## Prerequisites and proxy

- Kubernetes 1.31 or newer, a default StorageClass or a pre-provisioned volume,
  and an accessible Controller and Deployer image in the selected registry
  (`codenow/data-plane-update-controller`, `codenow/data-plane-deployer`).
  There is no fallback registry.
- `httpProxy` sets `HTTP_PROXY`, `HTTPS_PROXY` and `NO_PROXY` in the Controller
  Pod and is persisted for the Deployer Jobs. It does not configure the node
  container runtime: the nodes need their own proxy configuration to pull the
  Controller and Deployer images.
