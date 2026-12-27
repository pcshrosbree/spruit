//! The tokens that are put on the CBS link: a shared access signature made from a key, or a
//! Microsoft Entra ID token for a service principal with a certificate.

use std::time::Duration;

use aws_lc_rs::rand::SystemRandom;
use aws_lc_rs::signature::{RSA_PSS_SHA256, RsaKeyPair};
use aws_lc_rs::{digest, hmac};
use base64::Engine as _;
use base64::engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD};
use rustls_pki_types::pem::PemObject as _;
use rustls_pki_types::{CertificateDer, PrivatePkcs8KeyDer};
use serde_json::{Value, json};
use time::OffsetDateTime;

const AUTHORITY: &str = "https://login.microsoftonline.com";
const SCOPE: &str = "https://eventhubs.azure.net/.default";
const ASSERTION_TYPE: &str = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
/// How long Entra ID may accept one signed request for a token.
const ASSERTION_LIFETIME: i64 = 300;

/// A token as it is put, with its own expiry.
pub struct Token {
    pub value: String,
    pub kind: &'static str,
    pub expires: OffsetDateTime,
}

pub enum Source {
    Sas {
        key_name: String,
        key: String,
        lifetime: Duration,
    },
    Entra(Box<Entra>),
}

pub struct Entra {
    tenant: String,
    client: String,
    key: RsaKeyPair,
    thumbprint: String,
    http: reqwest::Client,
}

impl Source {
    /// Reads the sign-in from the variables that `README.md` names. An error never holds a value.
    pub fn from_env(
        auth: &str,
        lifetime: Duration,
        env: impl Fn(&str) -> Option<String>,
    ) -> Result<Self, String> {
        let value = |name: &str| env(name).filter(|v| !v.is_empty());
        if auth == "sas" {
            let key_name =
                value("SPRUIT_SAS_KEY_NAME").ok_or("--auth sas needs SPRUIT_SAS_KEY_NAME")?;
            let key =
                match (value("SPRUIT_SAS_KEY"), value("SPRUIT_SAS_KEY_FILE")) {
                    (Some(key), None) => key,
                    (None, Some(path)) => std::fs::read_to_string(path)
                        .map_err(|_| "SPRUIT_SAS_KEY_FILE names a file that could not be read")?
                        .trim()
                        .to_owned(),
                    _ => return Err(
                        "--auth sas needs exactly one of SPRUIT_SAS_KEY and SPRUIT_SAS_KEY_FILE"
                            .into(),
                    ),
                };
            if key.is_empty() {
                return Err("the SAS key file is empty".into());
            }
            return Ok(Self::Sas {
                key_name,
                key,
                lifetime,
            });
        }
        let (Some(tenant), Some(client), Some(path)) = (
            value("SPRUIT_TENANT"),
            value("SPRUIT_CLIENT"),
            value("SPRUIT_CERT"),
        ) else {
            return Err("--auth entra needs SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT".into());
        };
        let pem =
            std::fs::read(path).map_err(|_| "SPRUIT_CERT names a file that could not be read")?;
        Entra::new(tenant, client, &pem).map(|e| Self::Entra(Box::new(e)))
    }

    pub fn kind(&self) -> &'static str {
        match self {
            Self::Sas { .. } => "sas",
            Self::Entra(_) => "entra",
        }
    }

    /// Who signs in: the policy's name or the service principal's id, for a digest only.
    pub fn who(&self) -> &str {
        match self {
            Self::Sas { key_name, .. } => key_name,
            Self::Entra(e) => &e.client,
        }
    }

    /// A new token. An error names what failed in this tool's own words.
    pub async fn get(&self, audience: &str) -> Result<Token, &'static str> {
        match self {
            Self::Sas {
                key_name,
                key,
                lifetime,
            } => Ok(sas(
                key_name,
                key,
                audience,
                OffsetDateTime::now_utc() + *lifetime,
            )),
            Self::Entra(e) => e.get().await,
        }
    }
}

fn sas(key_name: &str, key: &str, audience: &str, expires: OffsetDateTime) -> Token {
    let se = expires.unix_timestamp();
    let sr = percent(audience);
    let signature = hmac::sign(
        &hmac::Key::new(hmac::HMAC_SHA256, key.as_bytes()),
        format!("{sr}\n{se}").as_bytes(),
    );
    let sig = percent(&STANDARD.encode(signature));
    Token {
        value: format!(
            "SharedAccessSignature sr={sr}&sig={sig}&se={se}&skn={}",
            percent(key_name)
        ),
        kind: "servicebus.windows.net:sastoken",
        // The signed expiry has whole seconds.
        expires: expires
            .replace_nanosecond(0)
            .expect("zero is a valid nanosecond"),
    }
}

/// Percent-encodes everything but letters, digits, `-`, `.` and `_`.
fn percent(text: &str) -> String {
    let mut out = String::new();
    for byte in text.bytes() {
        if byte.is_ascii_alphanumeric() || b"-._".contains(&byte) {
            out.push(char::from(byte));
        } else {
            out.push_str(&format!("%{byte:02X}"));
        }
    }
    out
}

impl Entra {
    fn new(tenant: String, client: String, pem: &[u8]) -> Result<Self, String> {
        let certificate =
            CertificateDer::from_pem_slice(pem).map_err(|_| "SPRUIT_CERT holds no certificate")?;
        let key = PrivatePkcs8KeyDer::from_pem_slice(pem)
            .map_err(|_| "SPRUIT_CERT holds no PKCS #8 private key")?;
        let key = RsaKeyPair::from_pkcs8(key.secret_pkcs8_der())
            .map_err(|_| "SPRUIT_CERT holds no RSA key")?;
        let http = reqwest::Client::builder()
            .https_only(true)
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .map_err(|_| "the HTTPS client could not be made")?;
        let thumbprint = URL_SAFE_NO_PAD.encode(digest::digest(&digest::SHA256, &certificate));
        Ok(Self {
            tenant,
            client,
            key,
            thumbprint,
            http,
        })
    }

    fn endpoint(&self) -> String {
        format!("{AUTHORITY}/{}/oauth2/v2.0/token", percent(&self.tenant))
    }

    async fn get(&self) -> Result<Token, &'static str> {
        let assertion = self.assertion(OffsetDateTime::now_utc().unix_timestamp())?;
        let form: String = [
            ("client_id", self.client.as_str()),
            ("scope", SCOPE),
            ("client_assertion_type", ASSERTION_TYPE),
            ("client_assertion", &assertion),
            ("grant_type", "client_credentials"),
        ]
        .map(|(name, value)| format!("{name}={}", percent(value)))
        .join("&");
        let reply = self
            .http
            .post(self.endpoint())
            .header("content-type", "application/x-www-form-urlencoded")
            .body(form)
            .send()
            .await
            .map_err(|_| "entra-request-failed")?;
        if !reply.status().is_success() {
            return Err("entra-refused");
        }
        let body = reply.bytes().await.map_err(|_| "entra-request-failed")?;
        let body: Value =
            serde_json::from_slice(&body).map_err(|_| "entra-reply-not-understood")?;
        let value = body["access_token"]
            .as_str()
            .ok_or("entra-reply-not-understood")?
            .to_owned();
        let expires = jwt_expiry(&value).ok_or("entra-token-without-expiry")?;
        Ok(Token {
            value,
            kind: "jwt",
            expires,
        })
    }

    /// The signed statement that stands in for a password.
    fn assertion(&self, now: i64) -> Result<String, &'static str> {
        let random = SystemRandom::new();
        let mut id = [0_u8; 16];
        aws_lc_rs::rand::SecureRandom::fill(&random, &mut id)
            .map_err(|_| "entra-signing-failed")?;
        let header = json!({ "alg": "PS256", "typ": "JWT", "x5t#S256": self.thumbprint });
        let claims = json!({
            "aud": self.endpoint(), "iss": self.client, "sub": self.client,
            "jti": URL_SAFE_NO_PAD.encode(id), "nbf": now, "exp": now + ASSERTION_LIFETIME,
        });
        let signed = [header, claims]
            .map(|part| URL_SAFE_NO_PAD.encode(part.to_string()))
            .join(".");
        let mut signature = vec![0; self.key.public_modulus_len()];
        self.key
            .sign(&RSA_PSS_SHA256, &random, signed.as_bytes(), &mut signature)
            .map_err(|_| "entra-signing-failed")?;
        Ok(format!("{signed}.{}", URL_SAFE_NO_PAD.encode(signature)))
    }
}

/// The `exp` claim of a token, which is its own expiry.
fn jwt_expiry(token: &str) -> Option<OffsetDateTime> {
    let claims = URL_SAFE_NO_PAD.decode(token.split('.').nth(1)?).ok()?;
    let claims: Value = serde_json::from_slice(&claims).ok()?;
    OffsetDateTime::from_unix_timestamp(claims["exp"].as_i64()?).ok()
}

#[cfg(test)]
mod tests {
    use aws_lc_rs::encoding::AsDer as _;
    use aws_lc_rs::rsa::{KeyPair, KeySize};
    use aws_lc_rs::signature::{KeyPair as _, RSA_PSS_2048_8192_SHA256, UnparsedPublicKey};

    use super::*;

    #[test]
    fn a_sas_token_is_the_one_computed_by_hand() {
        // The signature is `openssl dgst -sha256 -hmac key` over the resource, a line feed and 1700000000.
        let expires = OffsetDateTime::from_unix_timestamp(1_700_000_000).unwrap();
        let token = sas(
            "policy",
            "key",
            "amqp://ns.example/hub",
            expires + Duration::from_millis(400),
        );
        assert_eq!(
            token.value,
            "SharedAccessSignature sr=amqp%3A%2F%2Fns.example%2Fhub&sig=30D8OQ6wK6QGIpG9n9uevDI%2F2BOUeP0ir9vodb7xSd8%3D&se=1700000000&skn=policy"
        );
        assert_eq!(token.expires, expires);
    }

    #[test]
    fn a_jwts_expiry_is_its_own_claim() {
        let claims = URL_SAFE_NO_PAD.encode(r#"{"exp":1700000000}"#);
        assert_eq!(
            jwt_expiry(&format!("e30.{claims}.x"))
                .unwrap()
                .unix_timestamp(),
            1_700_000_000
        );
        assert!(jwt_expiry("e30.e30.x").is_none());
        assert!(jwt_expiry("not a token").is_none());
    }

    #[test]
    fn the_assertion_is_signed_by_the_key_in_the_file() {
        let pair = KeyPair::generate(KeySize::Rsa2048).unwrap();
        let der = pair.as_der().unwrap();
        let block = |label: &str, bytes: &[u8]| {
            format!(
                "-----BEGIN {label}-----\n{}\n-----END {label}-----\n",
                STANDARD.encode(bytes)
            )
        };
        let pem = block("PRIVATE KEY", der.as_ref()) + &block("CERTIFICATE", b"any bytes");
        let entra = Entra::new("tenant".into(), "client".into(), pem.as_bytes()).unwrap();
        let assertion = entra.assertion(1_700_000_000).unwrap();
        let (signed, signature) = assertion.rsplit_once('.').unwrap();
        let signature = URL_SAFE_NO_PAD.decode(signature).unwrap();
        let public = UnparsedPublicKey::new(&RSA_PSS_2048_8192_SHA256, pair.public_key().as_ref());
        public.verify(signed.as_bytes(), &signature).unwrap();
        let claims = URL_SAFE_NO_PAD
            .decode(signed.split('.').nth(1).unwrap())
            .unwrap();
        let claims: Value = serde_json::from_slice(&claims).unwrap();
        assert_eq!(
            claims["aud"],
            "https://login.microsoftonline.com/tenant/oauth2/v2.0/token"
        );
        assert_eq!(claims["exp"], 1_700_000_300_i64);
    }

    #[test]
    fn a_missing_sign_in_is_named_and_a_value_is_not() {
        let none = |_: &str| None;
        for (auth, name) in [("sas", "SPRUIT_SAS_KEY_NAME"), ("entra", "SPRUIT_CERT")] {
            let error = Source::from_env(auth, Duration::from_secs(60), none)
                .err()
                .unwrap();
            assert!(error.contains(name), "{error}");
        }
        let both = |name: &str| Some(format!("secret {name}"));
        let error = Source::from_env("sas", Duration::from_secs(60), both)
            .err()
            .unwrap();
        assert!(!error.contains("secret"));
    }
}
