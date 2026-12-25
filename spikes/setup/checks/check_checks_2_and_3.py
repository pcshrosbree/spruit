"""Offline check of checks-2-and-3.json, the template for the run of decision 0018's checks 2 and 3.

It compares what makes a run safe and fit for the checks with fixed values: the kinds of resources and how
many of each, none of them nested, conditional or in a loop; the hubs and their partitions, without Capture; keys off, and the Kafka endpoint asked to be off; one role for each of the two
identities, on the namespace; one rule for incoming traffic, SSH from the addresses given, on the only subnet;
one machine with both identities, that takes the given SSH key and no password; and no id in the usual form
but those of Azure's two built-in roles. It doesn't check that Azure accepts the template, and Azure's
own default network rules aren't in the file.

Usage: check_checks_2_and_3.py [TEMPLATE]
Default template: ../checks-2-and-3.json. Exit 0 when everything is as it should be, 1 otherwise. No
Azure call and no network.
"""

import json
import pathlib
import re
import sys
from collections import Counter

HERE = pathlib.Path(__file__).resolve().parent
SENDER = "2b629674-e913-4c01-ae53-ef4638d8f975"  # Azure Event Hubs Data Sender
RECEIVER = "a638d3c7-ab3a-418d-83e6-5f17a39d4fde"  # Azure Event Hubs Data Receiver
GUID = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
KINDS = {
    "Microsoft.ManagedIdentity/userAssignedIdentities": 1,
    "Microsoft.EventHub/namespaces": 1,
    "Microsoft.EventHub/namespaces/eventhubs": 3,
    "Microsoft.EventHub/namespaces/eventhubs/consumergroups": 3,
    "Microsoft.Authorization/roleAssignments": 2,
    "Microsoft.Network/networkSecurityGroups": 1,
    "Microsoft.Network/virtualNetworks": 1,
    "Microsoft.Network/publicIPAddresses": 1,
    "Microsoft.Network/networkInterfaces": 1,
    "Microsoft.Compute/virtualMachines": 1,
}
HUBS = {
    f"[concat(variables('namespaceName'), '/{n}')]": p for n, p in (("memory-1k", 1), ("memory-64k", 32), ("small", 4))
}
VARIABLES = {
    "namespaceId": "[resourceId('Microsoft.EventHub/namespaces', variables('namespaceName'))]",
    "receiverId": "[resourceId('Microsoft.ManagedIdentity/userAssignedIdentities', variables('receiverName'))]",
    "vmId": "[resourceId('Microsoft.Compute/virtualMachines', variables('vmName'))]",
    "nsgId": "[resourceId('Microsoft.Network/networkSecurityGroups', variables('nsgName'))]",
    "roleEventHubsDataSender": f"[subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '{SENDER}')]",
    "roleEventHubsDataReceiver": f"[subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '{RECEIVER}')]",
}
# The role, who gets it, and where.
ROLES = [
    (
        "[variables('roleEventHubsDataReceiver')]",
        "[reference(variables('receiverId'), '2023-01-31').principalId]",
        "[variables('namespaceId')]",
    ),
    (
        "[variables('roleEventHubsDataSender')]",
        "[reference(variables('vmId'), '2024-07-01', 'Full').identity.principalId]",
        "[variables('namespaceId')]",
    ),
]
SSH = {
    "priority": 1000,
    "direction": "Inbound",
    "access": "Allow",
    "protocol": "Tcp",
    "sourceAddressPrefix": "[parameters('sshSourcePrefix')]",
    "sourcePortRange": "*",
    "destinationAddressPrefix": "*",
    "destinationPortRange": "22",
}
LINUX = {
    "disablePasswordAuthentication": True,
    "ssh": {
        "publicKeys": [
            {
                "path": "[concat('/home/', parameters('adminUsername'), '/.ssh/authorized_keys')]",
                "keyData": "[parameters('sshPublicKey')]",
            }
        ]
    },
}


def problems(template):
    resources = template["resources"]
    out = []
    if Counter(r["type"] for r in resources) != KINDS or any(
        {"resources", "condition", "copy"} & r.keys() for r in resources
    ):
        return ["the kinds of resources, or how many there are of each, are not those of the run"]

    def of(kind):
        return [r for r in resources if r["type"] == kind]

    hubs = of("Microsoft.EventHub/namespaces/eventhubs")
    if {r["name"]: r["properties"].get("partitionCount") for r in hubs} != HUBS:
        out.append("the hubs or their partitions are not those of the checks")
    if any("captureDescription" in r["properties"] for r in hubs):
        out.append("a hub has Capture settings")
    if of("Microsoft.EventHub/namespaces")[0]["properties"].get("disableLocalAuth") is not True:
        out.append("the namespace's keys are not off")
    if of("Microsoft.EventHub/namespaces")[0]["properties"].get("kafkaEnabled") is not False:
        out.append("the template doesn't ask for the Kafka endpoint to be off")
    if any(template["variables"].get(name) != value for name, value in VARIABLES.items()):
        out.append("a variable that names a role or a resource has another value")
    given = [
        (r["properties"]["roleDefinitionId"], r["properties"]["principalId"], r.get("scope"))
        for r in of("Microsoft.Authorization/roleAssignments")
    ]
    if sorted(given, key=str) != ROLES:
        out.append("the roles are not one for sending and one for receiving, each on the namespace")
    rules = [r["properties"] for r in of("Microsoft.Network/networkSecurityGroups")[0]["properties"]["securityRules"]]
    subnets = of("Microsoft.Network/virtualNetworks")[0]["properties"]["subnets"]
    guards = [s["properties"].get("networkSecurityGroup") for s in subnets]
    if rules != [SSH] or guards != [{"id": "[variables('nsgId')]"}]:
        out.append("the one rule for incoming traffic is not SSH from the given addresses, on the only subnet")
    machine = of("Microsoft.Compute/virtualMachines")[0]
    if machine["properties"]["osProfile"]["linuxConfiguration"] != LINUX:
        out.append("the machine takes something else than the given SSH key")
    both = {"type": "SystemAssigned, UserAssigned", "userAssignedIdentities": {"[variables('receiverId')]": {}}}
    if machine.get("identity") != both:
        out.append("the machine doesn't have the two identities")
    for name in ("expires", "sshPublicKey", "sshSourcePrefix"):
        if "defaultValue" in template["parameters"][name]:
            out.append(f"{name} has a default, so it can be forgotten")
    if set(GUID.findall(json.dumps(template).lower())) != {SENDER, RECEIVER}:
        out.append("the file holds an id that is not one of the two roles'")
    return out


def main(argv):
    path = pathlib.Path(argv[0]) if argv else HERE.parent / "checks-2-and-3.json"
    found = problems(json.loads(path.read_text(encoding="utf-8")))
    for line in found:
        print(f"FAIL {line}")
    print(f"{path.name}: {len(found)} problems")
    return 1 if found else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
