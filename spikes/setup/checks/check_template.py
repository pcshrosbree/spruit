"""Offline structural checks of spruit-spikes.json, the contributor set-up template.

Two kinds of check, so that one change normally fails exactly one check:
- C01 owns structure: the whole JSON tree's key paths (every resource, nested or not, every
  property name, condition, location, scope and dependsOn key) must equal the frozen shape in
  expected-shape.json, and the resource count must match. A key that is absent, or present
  where it should not be (a condition on the storage account, a scope on a hub), is C01's.
- Every other check owns some leaf values and compares each with a fixed expectation, never with
  another part of the template. A value check skips a leaf that is absent: absence is C01's.
The exception is by design: an object below a nested array is also a new key path, so leaves()
shows it to C23 while C01 sees its key paths, and a runtime call there fails C01 and C23 both.

A mutation run, kept with the pull request's evidence rather than here, made at least two mutations
per check in copies of the template and its reference, and required that the check guarding a
mutation, and only that check, failed.

Usage: check_template.py [TEMPLATE] [LIVE-SETTINGS]
Defaults: ../spruit-spikes.json, and live-capture-settings.json beside this file: the
live set-up's Capture settings and hubs, as phase1.json held them at commit 3b51ee2
(https://github.com/pcshrosbree/spruit/blob/3b51ee2f8062d888e7c6a3a1f353f9b9eb1a4465/spikes/setup/phase1.json),
reduced to the parts C08 and C09 read. Exit 0 when every check
passes, 1 otherwise. No Azure call and no network.
"""

import json
import pathlib
import re
import sys

HERE = pathlib.Path(__file__).resolve().parent
MISSING = object()

# --- expectations ------------------------------------------------------------------------

T_ID = "Microsoft.ManagedIdentity/userAssignedIdentities"
T_SA = "Microsoft.Storage/storageAccounts"
T_CT = "Microsoft.Storage/storageAccounts/blobServices/containers"
T_NS = "Microsoft.EventHub/namespaces"
T_EH = "Microsoft.EventHub/namespaces/eventhubs"
T_RA = "Microsoft.Authorization/roleAssignments"

N_ID = "[variables('identityName')]"
N_SA = "[variables('storageName')]"
N_CT = "[concat(variables('storageName'), '/default/', variables('container'))]"
N_NS = "[variables('namespaceName')]"


def n_hub(short):
    return f"[concat(variables('namespaceName'), '/{short}')]"


def n_role(name_var):
    return f"[variables('{name_var}')]"


RESOURCE_COUNT = 10

EXPECTED_SCHEMA = "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#"
EXPECTED_CONTENT_VERSION = "1.0.0.0"

EXPECTED_API = {
    T_ID: "2023-01-31",
    T_SA: "2023-05-01",
    T_CT: "2023-05-01",
    T_NS: "2024-01-01",
    T_EH: "2024-01-01",
    T_RA: "2022-04-01",
}

EXPECTED_NAMES = {
    "suffix": "[parameters('suffix')]",
    "namespaceName": "[concat('spruit-spikes-', variables('suffix'))]",
    "storageName": "[concat('spruitcap', variables('suffix'))]",
    "container": "capture",
    # With the default suffix the identity keeps the live group's name; any other suffix names
    # the identity with the suffix, like everything else in the set-up.
    "identityName": "[if(equals(variables('suffix'), uniqueString(resourceGroup().id)), "
    "'spruit-capture-id', concat('spruit-capture-', variables('suffix')))]",
}

EXPECTED_IDS = {
    "identityId": "[resourceId('Microsoft.ManagedIdentity/userAssignedIdentities', variables('identityName'))]",
    "storageId": "[resourceId('Microsoft.Storage/storageAccounts', variables('storageName'))]",
    "containerId": "[resourceId('Microsoft.Storage/storageAccounts/blobServices/containers', variables('storageName'), 'default', variables('container'))]",
    "namespaceId": "[resourceId('Microsoft.EventHub/namespaces', variables('namespaceName'))]",
}

# Built-in role definition ids (Microsoft Learn, "Azure built-in roles").
ROLE_GUIDS = {
    "roleBlobDataContributor": "ba92f5b4-2d11-453d-a403-e96b0029c9fe",
    "roleEventHubsDataOwner": "f526a384-b230-433a-b45c-95f59c4a2dec",
}

# name variable -> (scope variable, principal expression, role variable). Data roles go on the
# set-up's own namespace and storage account only, so that they reach nothing else.
ROLE_ASSIGNMENTS = {
    "identityRoleName": ("storageId", "variables('identityId')", "roleBlobDataContributor"),
    "contributorHubsRoleName": ("namespaceId", "variables('contributorPrincipalId')", "roleEventHubsDataOwner"),
    "contributorBlobRoleName": ("storageId", "variables('contributorPrincipalId')", "roleBlobDataContributor"),
}

# The identity's principalId is a runtime call, owned by C23.
EXPECTED_PRINCIPAL_IDS = {
    "contributorHubsRoleName": "[variables('contributorPrincipalId')]",
    "contributorBlobRoleName": "[variables('contributorPrincipalId')]",
}
EXPECTED_PRINCIPAL_TYPES = {
    "identityRoleName": "ServicePrincipal",
    "contributorHubsRoleName": "[parameters('contributorPrincipalType')]",
    "contributorBlobRoleName": "[parameters('contributorPrincipalType')]",
}

# The principal that runs the deployment (deployer() is the only source, so no id is typed in), resolved
# only when roles are assigned, so a roles-off preview never evaluates deployer().
CONTRIBUTOR_ID = "[if(parameters('assignRoles'), deployer().objectId, '')]"
# Its user principal name, if deployer() gives one (a service principal has none).
CONTRIBUTOR_UPN = "[if(parameters('assignRoles'), if(contains(deployer(), 'userPrincipalName'), deployer().userPrincipalName, ''), '')]"

EXPECTED_TAGS = (
    "[union(createObject('project', 'spruit', 'purpose', 'spikes'), "
    "if(empty(parameters('deploymentId')), createObject(), createObject('spruit-deployment', parameters('deploymentId'))), "
    "if(empty(parameters('expires')), createObject(), createObject('expires', parameters('expires'))))]"
)

# The identity, account, container and namespace have no condition (C01: no condition key).
EXPECTED_CONDITIONS = {
    (T_RA, n_role("identityRoleName")): "[parameters('assignRoles')]",
    (T_RA, n_role("contributorHubsRoleName")): "[parameters('assignRoles')]",
    (T_RA, n_role("contributorBlobRoleName")): "[parameters('assignRoles')]",
    (T_EH, n_hub("spikes")): "[parameters('deployHubs')]",
    (T_EH, n_hub("seam")): "[parameters('deployHubs')]",
    (T_EH, n_hub("quiet")): "[parameters('deployHubs')]",
}

EXPECTED_PARAMETERS = {
    "location": {"type": "string", "defaultValue": "[resourceGroup().location]"},
    # Default as phase 1 (like with like for the live preview); 13 characters keep the storage
    # account name within 24.
    "suffix": {
        "type": "string",
        "defaultValue": "[uniqueString(resourceGroup().id)]",
        "minLength": 13,
        "maxLength": 13,
    },
    "deployHubs": {"type": "bool", "defaultValue": True},
    "assignRoles": {"type": "bool", "defaultValue": True},
    "contributorPrincipalType": {
        "type": "string",
        "defaultValue": "User",
        "allowedValues": ["User", "ServicePrincipal"],
    },
    "expires": {"type": "string", "defaultValue": ""},
    "deploymentId": {"type": "string", "defaultValue": ""},
}

# Outputs whose value has no runtime call; the other two are C23's.
EXPECTED_OUTPUT_VALUES = {
    "namespace": "[variables('namespaceName')]",
    "fullyQualifiedNamespace": "[concat(variables('namespaceName'), '.servicebus.windows.net')]",
    "storageAccount": "[variables('storageName')]",
    "container": "[variables('container')]",
    "contributorPrincipalId": "[variables('contributorPrincipalId')]",
    "contributorUserPrincipalName": CONTRIBUTOR_UPN,
}

# Every reference()/list*() call in the template, by JSON path. Each reads a resource that has
# no condition, so it is always deployed and the call always has something to read.
ALLOWED_RUNTIME = {
    f"resources[{T_RA}|{n_role('identityRoleName')}]/properties/principalId": (
        "[reference(variables('identityId'), '2023-01-31').principalId]"
    ),
    "outputs/blobEndpoint/value": "[reference(variables('storageId'), '2023-05-01').primaryEndpoints.blob]",
    "outputs/captureIdentityPrincipalId/value": "[reference(variables('identityId'), '2023-01-31').principalId]",
}


def role_dep(name_var, scope_var="storageId"):
    return f"[extensionResourceId(variables('{scope_var}'), 'Microsoft.Authorization/roleAssignments', variables('{name_var}'))]"


# Every hub waits for all three role assignments, because Azure checks the deployer's storage role
# when it creates a hub with Capture: even a direct one-step deployment creates no hub before the
# roles exist.
HUB_BASE_DEPS = [
    "[variables('namespaceId')]",
    "[variables('containerId')]",
    role_dep("identityRoleName"),
    role_dep("contributorBlobRoleName"),
    role_dep("contributorHubsRoleName", "namespaceId"),
]
EXPECTED_HUB_DEPS = {
    "spikes": set(HUB_BASE_DEPS),
    "seam": set(HUB_BASE_DEPS)
    | {"[resourceId('Microsoft.EventHub/namespaces/eventhubs', variables('namespaceName'), 'spikes')]"},
    "quiet": set(HUB_BASE_DEPS)
    | {"[resourceId('Microsoft.EventHub/namespaces/eventhubs', variables('namespaceName'), 'seam')]"},
}
EXPECTED_OTHER_DEPS = {
    (T_CT, N_CT): {"[variables('storageId')]"},
    (T_NS, N_NS): {"[variables('identityId')]"},
    (T_RA, n_role("identityRoleName")): {"[variables('identityId')]", "[variables('storageId')]"},
    (T_RA, n_role("contributorHubsRoleName")): {"[variables('namespaceId')]"},
    (T_RA, n_role("contributorBlobRoleName")): {"[variables('storageId')]"},
}

HUBS = ("spikes", "seam", "quiet")
CAPTURE_FIELDS = (  # every field of the capture variable but the destination identity (C10's)
    ("enabled",), ("encoding",), ("intervalInSeconds",), ("sizeLimitInBytes",), ("skipEmptyArchives",),
    ("destination", "name"), ("destination", "properties", "storageAccountResourceId"),
    ("destination", "properties", "blobContainer"), ("destination", "properties", "archiveNameFormat"),
)  # fmt: skip
IDENTITY_SUBTREE = ("destination", "identity")  # C10's; C09 skips exactly this subtree, key by key
SHAPE_FILE = HERE / "expected-shape.json"

# --- shared functions --------------------------------------------------------------------


def _key(x):
    return f"{x.get('type')}|{x.get('name')}" if isinstance(x, dict) else json.dumps(x)


def _holds_object(node):
    """True for an array that holds an object at any depth, directly or through nested arrays."""
    return isinstance(node, list) and any(isinstance(x, dict) or _holds_object(x) for x in node)


def shape(node, path=""):
    """Every key path in the tree. Resources (arrays of objects) are keyed by type|name, and an
    array holding objects only through nested arrays is walked too, each nested array keyed by its
    JSON; arrays of scalars, such as dependsOn, are leaf values."""
    out = set()
    if isinstance(node, dict):
        for k, v in node.items():
            p = f"{path}/{k}" if path else k
            out.add(p)
            out |= shape(v, p)
    elif _holds_object(node):
        for x in node:
            p = f"{path}[{_key(x)}]"
            out.add(p)
            out |= shape(x, p)
    return out


def no_duplicate_keys(pairs):
    """object_pairs_hook: refuse an object that names a key twice. Plain json keeps the last
    value silently, so a duplicate could hide a wrong first value from every check."""
    names = [k for k, _ in pairs]
    dups = sorted({k for k in names if names.count(k) > 1})
    if dups:
        raise ValueError(f"duplicate key {', '.join(json.dumps(k) for k in dups)}")
    return dict(pairs)


def load_json(path):
    return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=no_duplicate_keys)


def key_names(node):
    """Every object key in the tree, at any depth."""
    if isinstance(node, dict):
        for k, v in node.items():
            yield k
            yield from key_names(v)
    elif isinstance(node, list):
        for x in node:
            yield from key_names(x)


def leaves(node, path=""):
    """(path, value) for every scalar, scalar-list or empty-object leaf, with the same paths as
    shape(). An empty object is a leaf, so one put in place of a string is still compared."""
    if isinstance(node, dict) and node:
        for k, v in node.items():
            yield from leaves(v, f"{path}/{k}" if path else k)
    elif _holds_object(node):
        for x in node:
            yield from leaves(x, f"{path}[{_key(x)}]")
    else:
        yield path, node


def key_leaves(node, keys=(), skip=None):
    """(keys, value) for every leaf, walking objects and arrays as leaves() does, the keys as a
    tuple. A key that holds a path separator stays one key, so it cannot pass for a path into a
    subtree. An array element is the 1-tuple (type|name,), which no key, always a string, equals.
    The subtree at exactly the key tuple skip is not walked, and yields nothing."""
    if keys == skip:
        return
    if isinstance(node, dict) and node:
        for k, v in node.items():
            yield from key_leaves(v, (*keys, k), skip)
    elif _holds_object(node):
        for x in node:
            yield from key_leaves(x, (*keys, (_key(x),)), skip)
    else:
        yield keys, node


def dotted(keys):
    """A key tuple from key_leaves() for a message: keys joined by dots, array elements in brackets."""
    return ".".join(k if isinstance(k, str) else f"[{k[0]}]" for k in keys)


def scalars(value):
    """Every scalar in a leaf value, through arrays nested to any depth."""
    if isinstance(value, list):
        for x in value:
            yield from scalars(x)
    else:
        yield value


def res(t, rtype, name):
    for r in t.get("resources", []):
        if isinstance(r, dict) and r.get("type") == rtype and r.get("name") == name:
            return r
    return None


def at(node, *path):
    for k in path:
        if not isinstance(node, dict) or k not in node:
            return MISSING
        node = node[k]
    return node


def rat(t, rtype, name, *path):
    r = res(t, rtype, name)
    return MISSING if r is None else at(r, *path)


def same(a, b):
    """Equal as JSON: the same JSON types all the way down (Python's True == 1 is not enough)."""
    if type(a) is not type(b):
        return False
    if isinstance(a, dict):
        return a.keys() == b.keys() and all(same(a[k], b[k]) for k in a)
    if isinstance(a, list):
        return len(a) == len(b) and all(same(x, y) for x, y in zip(a, b))
    return a == b


def expect(out, what, actual, wanted):
    if actual is MISSING:
        return
    if not same(actual, wanted):
        out.append(f"{what}: {json.dumps(actual)} (want {json.dumps(wanted)})")


def expect_dependencies(out, what, actual, wanted):
    """Compare a dependsOn value with the wanted set of resource ids. A value that is not a list of
    strings is reported as it is, since a set of it would crash (`[[]]`, `5`) or mislead (a string
    becomes its characters)."""
    if actual is MISSING:
        return
    if not (isinstance(actual, list) and all(isinstance(x, str) for x in actual)):
        out.append(f"{what} dependsOn: {json.dumps(actual)} is not a list of strings")
    elif set(actual) != wanted:
        out.append(f"{what} dependsOn: extra {sorted(set(actual) - wanted)}, missing {sorted(wanted - set(actual))}")


# --- checks ------------------------------------------------------------------------------


def c01_shape(t, p):
    """Structure: the whole tree's key paths equal the frozen shape, and 10 resources; no key
    holds a path separator."""
    out = []
    want = set(load_json(SHAPE_FILE))
    got = shape(t)
    # A key such as "properties/principalId" would give the same path as a nested key.
    for k in sorted(set(key_names(t))):
        if "/" in k:
            out.append(f"key {json.dumps(k)} holds a path separator")
    for k in sorted(got - want):
        out.append(f"unexpected key {k}")
    for k in sorted(want - got):
        out.append(f"missing key {k}")
    if len(t.get("resources", [])) != RESOURCE_COUNT:
        out.append(f"{len(t.get('resources', []))} resources (want {RESOURCE_COUNT})")
    return out


def c02_api_versions(t, p):
    """Each resource type at its pinned API version, and the template's $schema and contentVersion."""
    out = []
    expect(out, "$schema", at(t, "$schema"), EXPECTED_SCHEMA)
    expect(out, "contentVersion", at(t, "contentVersion"), EXPECTED_CONTENT_VERSION)
    for r in t.get("resources", []):
        if isinstance(r, dict) and r.get("type") in EXPECTED_API:
            expect(out, f"apiVersion of {r.get('name')}", at(r, "apiVersion"), EXPECTED_API[r["type"]])
    return out


def c03_names(t, p):
    """Names end in the suffix parameter (default as on main: uniqueString(resourceGroup().id))."""
    out = []
    for k, v in EXPECTED_NAMES.items():
        expect(out, f"variables.{k}", at(t, "variables", k), v)
    return out


def c04_resource_ids(t, p):
    """The id variables name exactly the identity, account, container and namespace."""
    out = []
    for k, v in EXPECTED_IDS.items():
        expect(out, f"variables.{k}", at(t, "variables", k), v)
    return out


def c05_storage(t, p):
    """Storage account: shared key off, public blob access off, TLS 1.2, HTTPS only, as main."""
    out = []
    want = {
        ("properties", "accessTier"): "Hot",
        ("properties", "allowSharedKeyAccess"): False,
        ("properties", "allowBlobPublicAccess"): False,
        ("properties", "minimumTlsVersion"): "TLS1_2",
        ("properties", "supportsHttpsTrafficOnly"): True,
        ("sku", "name"): "Standard_LRS",
        ("kind",): "StorageV2",
    }
    for path, v in want.items():
        expect(out, f"storage {'.'.join(path)}", rat(t, T_SA, N_SA, *path), v)
    return out


def c06_container(t, p):
    """Container: no public access."""
    out = []
    expect(out, "container publicAccess", rat(t, T_CT, N_CT, "properties", "publicAccess"), "None")
    return out


def c07_namespace(t, p):
    """Namespace: Standard, 1 TU, auto-inflate off, local auth off, TLS 1.2, user-assigned identity."""
    out = []
    want = {
        ("sku", "name"): "Standard",
        ("sku", "tier"): "Standard",
        ("sku", "capacity"): 1,
        ("properties", "isAutoInflateEnabled"): False,
        ("properties", "disableLocalAuth"): True,
        ("properties", "minimumTlsVersion"): "1.2",
        ("properties", "publicNetworkAccess"): "Enabled",
        ("identity", "type"): "UserAssigned",
        ("identity", "userAssignedIdentities", "[variables('identityId')]"): {},
    }
    for path, v in want.items():
        expect(out, f"namespace {'.'.join(path)}", rat(t, T_NS, N_NS, *path), v)
    return out


def c08_hubs(t, p):
    """Hubs: partition count and retention equal to phase1.json's."""
    out = []
    for h in HUBS:
        for path in (
            ("partitionCount",),
            ("retentionDescription", "cleanupPolicy"),
            ("retentionDescription", "retentionTimeInHours"),
        ):
            ref = rat(p, T_EH, n_hub(h), "properties", *path)
            if ref is MISSING:
                out.append(f"hub {h} {'.'.join(path)}: missing from phase1 reference")
                continue
            expect(out, f"hub {h} {'.'.join(path)}", rat(t, T_EH, n_hub(h), "properties", *path), ref)
    return out


def c09_capture(t, p):
    """Capture: each listed field of the capture variable, and each hub's captureDescription,
    equal to the reference's; the destination identity is C10's. As in C08, a listed field missing
    from the reference fails, and so does a reference field the list does not name."""
    out = []
    for path in CAPTURE_FIELDS:
        ref = at(p, "variables", "capture", *path)
        if ref is MISSING:
            out.append(f"variables.capture.{'.'.join(path)}: missing from phase1 reference")
            continue
        expect(out, f"variables.capture.{'.'.join(path)}", at(t, "variables", "capture", *path), ref)
    for keys, _ in key_leaves(at(p, "variables", "capture"), skip=IDENTITY_SUBTREE):
        if keys not in CAPTURE_FIELDS and keys[: len(IDENTITY_SUBTREE)] != IDENTITY_SUBTREE:
            out.append(f"variables.{dotted(('capture', *keys))}: in the phase1 reference but not checked")
    for h in HUBS:
        ref = rat(p, T_EH, n_hub(h), "properties", "captureDescription")
        if ref is MISSING:
            out.append(f"hub {h} captureDescription: missing from phase1 reference")
            continue
        expect(out, f"hub {h} captureDescription", rat(t, T_EH, n_hub(h), "properties", "captureDescription"), ref)
    return out


def c10_capture_identity(t, p):
    """Capture writes with the template's own user-assigned identity."""
    out = []
    base = ("variables", "capture", "destination", "identity")
    expect(out, "capture identity type", at(t, *base, "type"), "UserAssigned")
    expect(out, "capture identity id", at(t, *base, "userAssignedIdentity"), "[variables('identityId')]")
    return out


def c11_role_scopes(t, p):
    """Each role assignment's scope is exactly the set-up's storage account or namespace: never
    the group, the subscription or any other resource."""
    out = []
    for name_var, (scope_var, _, _) in ROLE_ASSIGNMENTS.items():
        expect(out, f"scope of {name_var}", rat(t, T_RA, n_role(name_var), "scope"), f"[variables('{scope_var}')]")
    return out


def c12_role_definitions(t, p):
    """Built-in role definition ids, by id, and each assignment grants its own role."""
    out = []
    for k, g in ROLE_GUIDS.items():
        expect(
            out,
            f"variables.{k}",
            at(t, "variables", k),
            f"[subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '{g}')]",
        )
    for name_var, (_, _, role_var) in ROLE_ASSIGNMENTS.items():
        expect(
            out,
            f"roleDefinitionId of {name_var}",
            rat(t, T_RA, n_role(name_var), "properties", "roleDefinitionId"),
            f"[variables('{role_var}')]",
        )
    return out


def c13_role_names(t, p):
    """Deterministic role-assignment names: guid(scope, principal, role)."""
    out = []
    for name_var, (scope_var, principal, role_var) in ROLE_ASSIGNMENTS.items():
        expect(
            out,
            f"variables.{name_var}",
            at(t, "variables", name_var),
            f"[guid(variables('{scope_var}'), {principal}, variables('{role_var}'))]",
        )
    return out


def c14_conditions(t, p):
    """Conditions: assignRoles for the three role assignments, deployHubs for the three hubs."""
    out = []
    for (rtype, name), want in EXPECTED_CONDITIONS.items():
        expect(out, f"condition of {name}", rat(t, rtype, name, "condition"), want)
    return out


def c15_principals(t, p):
    """Who gets each role: the contributor's resolved id with the given type; the identity as a
    service principal (its id expression is C23's)."""
    out = []
    for name_var, want in EXPECTED_PRINCIPAL_IDS.items():
        expect(out, f"principalId of {name_var}", rat(t, T_RA, n_role(name_var), "properties", "principalId"), want)
    for name_var, want in EXPECTED_PRINCIPAL_TYPES.items():
        expect(out, f"principalType of {name_var}", rat(t, T_RA, n_role(name_var), "properties", "principalType"), want)
    return out


def c16_contributor_id(t, p):
    """The contributor is the deploying principal, resolved only when roles are assigned."""
    out = []
    expect(out, "variables.contributorPrincipalId", at(t, "variables", "contributorPrincipalId"), CONTRIBUTOR_ID)
    return out


def c17_hub_dependencies(t, p):
    """Every hub waits for the namespace, the container and all three role assignments
    (Capture and the linked access check need them), and the hubs stay serialized."""
    out = []
    for h, want in EXPECTED_HUB_DEPS.items():
        expect_dependencies(out, f"hub {h}", rat(t, T_EH, n_hub(h), "dependsOn"), want)
    return out


def c18_other_dependencies(t, p):
    """Exact dependsOn of the container, namespace and role assignments."""
    out = []
    for (rtype, name), want in EXPECTED_OTHER_DEPS.items():
        expect_dependencies(out, name, rat(t, rtype, name, "dependsOn"), want)
    return out


def c19_parameters(t, p):
    """Parameter types, defaults and allowed values as stated."""
    out = []
    for name, spec in EXPECTED_PARAMETERS.items():
        for k, v in spec.items():
            expect(out, f"parameter {name}.{k}", at(t, "parameters", name, k), v)
    return out


def c20_tags(t, p):
    """Tags: project and purpose always; spruit-deployment and expires only when given; on every
    resource that takes tags."""
    out = []
    expect(out, "variables.tags", at(t, "variables", "tags"), EXPECTED_TAGS)
    for rtype, name in ((T_ID, N_ID), (T_SA, N_SA), (T_NS, N_NS)):
        expect(out, f"tags of {name}", rat(t, rtype, name, "tags"), "[variables('tags')]")
    return out


def c21_outputs(t, p):
    """Outputs: all strings; names, FQDN, account, container, and the contributor's id and UPN,
    each read from deployer() only with roles on (the two runtime outputs are C23's)."""
    out = []
    for name in list(EXPECTED_OUTPUT_VALUES) + ["blobEndpoint", "captureIdentityPrincipalId"]:
        expect(out, f"output {name} type", at(t, "outputs", name, "type"), "string")
    for name, v in EXPECTED_OUTPUT_VALUES.items():
        expect(out, f"output {name}", at(t, "outputs", name, "value"), v)
    return out


GUID = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
SECRETISH = re.compile(
    r"(AccountKey=|SharedAccessKey|SharedAccessSignature|sig=|listKeys|listAccountSas|"
    r"connectionString|password|secret|BEGIN [A-Z ]*PRIVATE KEY|/subscriptions/|tenantId)",
    re.IGNORECASE,
)
# A key-like run: 40 or more base64 characters that include a digit (resource type paths such
# as Microsoft.Storage/storageAccounts/... are long runs too, but carry no digit).
KEYLIKE = re.compile(r"[A-Za-z0-9+/]{40,}={0,2}")


def c22_no_secret_or_id_literals(t, p):
    """No GUID literal except the two role definitions; nothing that looks like a key, a SAS, a
    connection string, a subscription path or a tenant id."""
    out = []
    text = json.dumps(t)
    allowed = set(ROLE_GUIDS.values())
    for g in GUID.findall(text):
        if g.lower() not in allowed:
            out.append(f"GUID literal {g}")
    for m in SECRETISH.findall(text):
        out.append(f"secret-like literal {m!r}")
    for m in KEYLIKE.findall(text):
        if any(ch.isdigit() for ch in m):
            out.append(f"key-like literal {m[:12]}...")
    return out


RUNTIME = re.compile(r"\b(reference|list[a-z0-9]*)\s*\(", re.IGNORECASE)


def c23_runtime_calls(t, p):
    """Every reference()/list*() call, in any letter case, through any id and in arrays nested to
    any depth, is one of the three allowed expressions at its allowed place, each reading a
    resource with no condition. ARM evaluates such calls even for a skipped resource, so any other
    call could break assignRoles false or deployHubs false."""
    out = []
    for path, value in leaves(t):
        for v in scalars(value):
            if isinstance(v, str) and RUNTIME.search(v) and ALLOWED_RUNTIME.get(path) != v:
                out.append(f"runtime call not allowed at {path}: {v}")
    for k in sorted(set(key_names(t))):
        if RUNTIME.search(k):
            out.append(f"runtime call in a key: {json.dumps(k)}")
    # Each allowed value read directly, whatever it holds; a missing one is C01's.
    direct = {
        f"resources[{T_RA}|{n_role('identityRoleName')}]/properties/principalId": rat(
            t, T_RA, n_role("identityRoleName"), "properties", "principalId"
        ),
        "outputs/blobEndpoint/value": at(t, "outputs", "blobEndpoint", "value"),
        "outputs/captureIdentityPrincipalId/value": at(t, "outputs", "captureIdentityPrincipalId", "value"),
    }
    for path, v in ALLOWED_RUNTIME.items():
        got = direct[path]
        if got is not MISSING and not same(got, v):
            out.append(f"{path}: {json.dumps(got)} (want {json.dumps(v)})")
    return out


def c24_locations(t, p):
    """Every resource that has a region takes the location parameter (single region)."""
    out = []
    for rtype, name in ((T_ID, N_ID), (T_SA, N_SA), (T_NS, N_NS)):
        expect(out, f"location of {name}", rat(t, rtype, name, "location"), "[parameters('location')]")
    return out


CHECKS = [
    ("C01", c01_shape),
    ("C02", c02_api_versions),
    ("C03", c03_names),
    ("C04", c04_resource_ids),
    ("C05", c05_storage),
    ("C06", c06_container),
    ("C07", c07_namespace),
    ("C08", c08_hubs),
    ("C09", c09_capture),
    ("C10", c10_capture_identity),
    ("C11", c11_role_scopes),
    ("C12", c12_role_definitions),
    ("C13", c13_role_names),
    ("C14", c14_conditions),
    ("C15", c15_principals),
    ("C16", c16_contributor_id),
    ("C17", c17_hub_dependencies),
    ("C18", c18_other_dependencies),
    ("C19", c19_parameters),
    ("C20", c20_tags),
    ("C21", c21_outputs),
    ("C22", c22_no_secret_or_id_literals),
    ("C23", c23_runtime_calls),
    ("C24", c24_locations),
]


def nesting_depth(node):
    """How deep objects and arrays nest, counted without recursion."""
    deepest, stack = 0, [(node, 0)]
    while stack:
        n, d = stack.pop()
        if isinstance(n, (dict, list)):
            deepest = max(deepest, d + 1)
            stack.extend((x, d + 1) for x in (n.values() if isinstance(n, dict) else n))
    return deepest


def run_checks(template, phase1):
    """Map each check id to its list of problems (empty when it passes). A check whose walk runs
    out of recursion depth fails with a short message, not a traceback."""
    results = {}
    for cid, fn in CHECKS:
        try:
            results[cid] = fn(template, phase1)
        except RecursionError:
            results[cid] = [
                f"{cid} stopped: nested too deeply to walk (template {nesting_depth(template)} levels deep, "
                f"reference {nesting_depth(phase1)})"
            ]
    return results


def shown(line):
    r"""LINE as stdout's encoding can write it: a character it can't hold, such as a lone surrogate
    (JSON can carry "\ud800"), comes out escaped, so the run still reports every check and its
    summary. A stream with no encoding, such as io.StringIO, is treated as UTF-8."""
    enc = getattr(sys.stdout, "encoding", None) or "utf-8"
    return line.encode(enc, "backslashreplace").decode(enc)


def main(argv):
    tpath = pathlib.Path(argv[1]) if len(argv) > 1 else HERE.parent / "spruit-spikes.json"
    ppath = pathlib.Path(argv[2]) if len(argv) > 2 else HERE / "live-capture-settings.json"
    loaded = []
    for path in (tpath, ppath):
        try:
            loaded.append(load_json(path))
        except (ValueError, RecursionError) as e:  # json.JSONDecodeError is a ValueError too
            print(shown(f"FAIL {path.name}: {e}"))
            return 1
    template, phase1 = loaded
    results = run_checks(template, phase1)
    failed = 0
    for cid, fn in CHECKS:
        problems = results[cid]
        doc = " ".join((fn.__doc__ or "").split())  # the whole summary, on one line
        print(shown(f"{'FAIL' if problems else 'ok  '} {cid} {doc}"))
        for pr in problems:
            print(shown(f"       {pr}"))
        failed += bool(problems)
    print(f"{len(CHECKS) - failed} of {len(CHECKS)} checks pass")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
