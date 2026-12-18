"""Settings shared by the live probes, all from the environment.

SPRUIT_FQNS    the namespace's host name, such as NAMESPACE.servicebus.windows.net
SPRUIT_TENANT  the service principal's tenant id
SPRUIT_CLIENT  the service principal's client (application) id
SPRUIT_CERT    a PEM file holding the principal's certificate and private key

No keys or connection strings: the namespace has local (SAS) authentication turned off.
"""

import os

from azure.identity import CertificateCredential


def fqns():
    return os.environ["SPRUIT_FQNS"]


def credential():
    return CertificateCredential(os.environ["SPRUIT_TENANT"], os.environ["SPRUIT_CLIENT"], os.environ["SPRUIT_CERT"])
