"""Sign one Pi CSR with a fresh, in-memory CA. Requires Python cryptography."""
import argparse
import datetime as dt
import ipaddress
from pathlib import Path

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID


def issue(common_name, key, days, ca):
    cert = (x509.CertificateBuilder()
            .subject_name(x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, common_name)]))
            .issuer_name(issuer)
            .public_key(key)
            .serial_number(x509.random_serial_number())
            .not_valid_before(now - dt.timedelta(hours=1))
            .not_valid_after(now + dt.timedelta(days=days))
            .add_extension(x509.BasicConstraints(ca, 0 if ca else None), True)
            .add_extension(x509.SubjectKeyIdentifier.from_public_key(key), False)
            .add_extension(x509.AuthorityKeyIdentifier.from_issuer_public_key(signing.public_key()), False)
            .add_extension(x509.KeyUsage(not ca, False, False, False, False, ca, ca, False, False), True)
            .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.SERVER_AUTH]), False))
    if not ca:
        names = [x509.IPAddress(ipaddress.ip_address(args.address)),
                 x509.DNSName(args.host), x509.DNSName(args.host + ".local")]
        cert = cert.add_extension(x509.SubjectAlternativeName(names), False)
    return cert.sign(signing, hashes.SHA256())


parser = argparse.ArgumentParser()
parser.add_argument("csr", type=Path)
parser.add_argument("host")
parser.add_argument("address")
parser.add_argument("output", type=Path)
args = parser.parse_args()
csr = x509.load_pem_x509_csr(args.csr.read_bytes())
if not csr.is_signature_valid:
    raise ValueError("Invalid request signature")
now = dt.datetime.now(dt.timezone.utc)
signing = ec.generate_private_key(ec.SECP256R1())
title = "Sprinkler Controller Local CA"
issuer = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, title)])
root = issue(title, signing.public_key(), 825, True)
server = issue(args.host + ".local", csr.public_key(), 800, False)
args.output.mkdir()
(args.output / "Sprinkler-CA.cer").write_bytes(root.public_bytes(serialization.Encoding.DER))
(args.output / "Sprinkler-CA.pem").write_bytes(root.public_bytes(serialization.Encoding.PEM))
(args.output / "server.pem").write_bytes(server.public_bytes(serialization.Encoding.PEM))
print("CA SHA256", root.fingerprint(hashes.SHA256()).hex())
print("Server certificate expires", server.not_valid_after_utc)
