# Setting up Azure

Most work on Spruit needs no Azure at all. This page says who needs it, what to install, and how
to sign in. The set-up itself is in [Setting it up](../../spikes/README.md#setting-it-up), beside
its template.

## Who needs Azure

You need no Azure account for the documentation, the tooling, the specification outline or the
decoder prototype.

You need your own Azure set-up to run the [spikes](../../spikes/README.md), the
[live tests](testing.md#live-tests) or the geo-replication experiment
([#15](https://github.com/pcshrosbree/spruit/issues/15)). The Event Hubs emulator cannot stand in
for it, because it does not support Capture ([Platform facts](../design/platform-facts.md)).
The project's own checks and runs do not use it either, because using it means accepting
Microsoft's terms for it. You may use it locally, for tests that need no Capture.
Geo-replication needs the Premium or Dedicated tier, which the spikes' set-up does not use
([Geo-replication in Azure Event Hubs](https://learn.microsoft.com/azure/event-hubs/geo-replication),
read 18 December 2026).

## What you need

| What | Mandatory | What it is for | Instructions |
| --- | --- | --- | --- |
| An Azure subscription in which you may create a resource group and write role assignments | Yes | The set-up creates resources and role assignments; [Setting it up](../../spikes/README.md#setting-it-up) says which roles allow it | [Create an Azure account](https://azure.microsoft.com/pricing/purchase-options/azure-account) |
| The Azure CLI | Yes | Deploying the template and signing in | [Windows](https://learn.microsoft.com/cli/azure/install-azure-cli-windows), [Linux](https://learn.microsoft.com/cli/azure/install-azure-cli-linux), [macOS](https://learn.microsoft.com/cli/azure/install-azure-cli-macos) |
| Signing in as a user | Yes | The deployment and the spike tools use your own sign-in | [Signing in](#signing-in) |
| Docker | No | Running the deployment commands without installing the Azure CLI; the spike tools still need the CLI where they run when they use your own sign-in ([Running the tools](../../spikes/README.md#running-the-tools)) | [Run the Azure CLI in a Docker container](https://learn.microsoft.com/cli/azure/run-azure-cli-docker); Docker itself: [Get Docker](https://docs.docker.com/get-started/get-docker/) |
| Azure Storage Explorer | No | Looking at the Capture blobs | [Get started with Storage Explorer](https://learn.microsoft.com/azure/storage/storage-explorer/vs-azure-tools-storage-manage-with-storage-explorer) |
| Azurite | No | Local blob storage, for tests that need no Capture | [Use the Azurite emulator](https://learn.microsoft.com/azure/storage/common/storage-use-azurite) |
| The Event Hubs emulator | No | A local hub, for tests that need no Capture | [Event Hubs emulator overview](https://learn.microsoft.com/azure/event-hubs/overview-emulator) |

## Signing in

By default the Azure CLI signs you in through your browser on Linux and macOS, and through Web
Account Manager on Windows; if your account belongs to more than one tenant, you choose the one
that holds your subscription
([Sign in interactively](https://learn.microsoft.com/cli/azure/authenticate-azure-cli-interactively),
read 18 December 2026).

Microsoft has been rolling out mandatory multifactor authentication for Azure CLI users who
create, update or delete resources, as the set-up does, and recommends Azure CLI 2.76 or later
for it
([Mandatory multifactor authentication for Azure](https://learn.microsoft.com/entra/identity/authentication/concept-mandatory-multifactor-authentication),
read 18 December 2026). Your organisation's Conditional Access policies may ask for more or block a
sign-in; if yours is refused, ask your tenant's administrator.

## The set-up

See [Setting it up](../../spikes/README.md#setting-it-up) for the deployment, what it costs while
it exists, and how to delete it. The set-up has been run once as written, in a new resource group,
in public Azure, from Linux.
