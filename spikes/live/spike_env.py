"""Settings shared by the live probes, all from the environment.

SPRUIT_FQNS    the namespace's host name, such as NAMESPACE.servicebus.windows.net
SPRUIT_TENANT  the service principal's tenant id
SPRUIT_CLIENT  the service principal's client (application) id
SPRUIT_CERT    a PEM file holding the principal's certificate and private key

Set all three of SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT to sign in as the service principal,
or none of them to sign in as the Azure CLI's active account (`az login`; `az account show` names it).
No keys or connection strings: the namespace has local (SAS) authentication turned off.
"""

import os

from azure.identity import AzureCliCredential, CertificateCredential

CERT_VARIABLES = ("SPRUIT_TENANT", "SPRUIT_CLIENT", "SPRUIT_CERT")


def fqns():
    return os.environ["SPRUIT_FQNS"]


def credential():
    # Some but not all of the three set is refused, so that a mistyped name does not quietly fall
    # back to a different identity.
    present = [name for name in CERT_VARIABLES if os.environ.get(name)]
    if len(present) == len(CERT_VARIABLES):
        return CertificateCredential(
            os.environ["SPRUIT_TENANT"], os.environ["SPRUIT_CLIENT"], os.environ["SPRUIT_CERT"]
        )
    if present:
        raise SystemExit(
            "set all of SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT, or none to sign in with the Azure CLI"
        )
    return AzureCliCredential()
