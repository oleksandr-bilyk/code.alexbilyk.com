---
published: true
---

# Test Your App's Entra Sign-In Locally with Azure Double

A fake signed-in user can test what your app does *after* login. It can't tell
you whether the browser can complete the redirect, whether your callback works,
or whether your app can redeem an authorization code for tokens.

[Azure Double](https://github.com/Azure/double) can exercise that whole local
OpenID Connect round trip without sending the app to a live Microsoft Entra ID
tenant. The important part isn't just starting an emulator: the browser and the
app must both reach and trust its HTTPS endpoint.

> **tl;dr:** Start Azure Double and verify one request first. Then put it in the
> app's network namespace, configure a local HTTPS authority, and test the
> browser redirect *and* the app's token exchange. This tests your app against
> Azure Double; it does not prove that Microsoft Entra ID will behave exactly
> the same way.

## Start with one request

Build and install Azure Double in WSL by following its official
[Linux setup](https://github.com/Azure/double/blob/main/docs/getting-started.md#set-up-linux)
and [Linux install](https://github.com/Azure/double/blob/main/docs/getting-started.md#install-on-linux)
instructions. The guide builds from source, and its package commands target
Azure Linux 4; use your distro's equivalents on other distributions.

Start it from that same WSL distro:

```bash
azure-double start
```

The process stays in the foreground and prints the portal and service
addresses when the listeners are ready. Before involving your app, follow the
upstream [group membership walkthrough](https://github.com/Azure/double/blob/main/docs/getting-started.md#try-it-check-a-group-membership):
it loads a synthetic tenant, gets a token, and calls the local Microsoft Graph
listener. A working request is a better smoke test than a portal that merely
opens.

## Put the emulator where the app can reach it

If you're building Azure Double itself, the repository has a supported
[Azure Linux 4 dev container](https://github.com/Azure/double/blob/main/CONTRIBUTING.md#use-the-dev-container).
If you're using it from your app's dev container, decide where the emulator
will run before wiring up the app. By default, a container does not share
`localhost` with WSL or a sibling container. Running the emulator in the app
container's network namespace lets the app use a loopback listener.

The browser has a separate networking path. It must reach both the sign-in
endpoint and the app's callback. In the example below, the browser is VS Code's
integrated browser, whose remote proxy reaches the dev container's `localhost`.
If your browser uses a different path, adjust the listener and callback
addresses accordingly.

## Exercise the sign-in round trip

In [Azure/double#287](https://github.com/Azure/double/issues/287), one team used
Azure Double as a local OpenID Connect authority for an app running in a dev
container. They configured a trusted HTTPS listener using the
[HTTPS listener guide](https://github.com/Azure/double/blob/main/docs/start-azure-double.md#serve-a-listener-over-https),
then tested three steps:

1. **Register a synthetic tenant.** Add a test user, the app's callback URL,
   and the public certificate for the app's development credential.
2. **Redirect the browser.** The app sends the browser to Azure Double. After
   the test user signs in, Azure Double returns the browser to the registered
   callback with an authorization code.
3. **Redeem the code.** The app calls Azure Double's token endpoint over HTTPS
   and signs a client assertion with its development private key. Azure Double
   verifies that assertion against the public certificate registered for the
   app.

The browser returning to the callback isn't the end of the test. The browser
can reach and trust the authority while the app in the container still can't.
The token exchange is where that difference shows up.

## Keep the credentials separate

There are several keys in this setup, and they do different jobs:

- The **local CA signing key** issues the HTTPS server certificate. Keep it in
  your private developer state directory; don't mount it into containers.
- The **HTTPS server key and certificate** identify Azure Double to the
  browser and the app. Mount them into the emulator, and have both clients
  trust the CA's public certificate. Keep certificate-chain and hostname
  verification enabled.
- The **OAuth app private key** signs the app's client assertion. Keep it with
  the app; register only its public certificate with Azure Double. This is
  OAuth client authentication, not mutual TLS.
- Azure Double's **OIDC token-signing keys** sign the tokens it issues. They
  are separate from both the HTTPS server key and the OAuth app key.

## Know what the test proves

This setup exercises your app's redirect, callback, and token exchange against
Azure Double, without a live tenant or production credentials. It does not
validate Microsoft Entra ID itself, nor does it guarantee that every Entra
feature or policy behaves identically in the emulator. Keep a separate test
against the real service for behavior that matters specifically to Entra.

Use Azure Double's [Local sign-in guide](https://github.com/Azure/double/blob/main/docs/services/entra/README.md#local-sign-in)
to configure your app. The appendix records one team's certificate and
container setup in more detail. Keep the endpoints local and certificate
verification on.

## Technical appendix

The full setup reference from [Azure/double#287](https://github.com/Azure/double/issues/287)
is reproduced below. It describes one team's setup, not a requirement for using Azure Double.

<details markdown="1">
<summary>Local HTTPS for a Hermetic Web Service Dev Container</summary>

# Local HTTPS for a Hermetic Web Service Dev Container

Use **one developer-local certificate authority (CA)** to sign TLS certificates for local HTTPS endpoints. The SDK and browser trust the **public CA certificate**. Each emulator receives a **server certificate and its matching private key**, but never the CA signing key. Certificate-chain and hostname verification stay enabled.

This works for different third-party emulators listening on `https://localhost:<port>`. A TLS certificate identifies the **hostname**, not the port, so the same CA can sign separate `localhost` certificates for several emulators without requiring a new trust anchor for each one.

## 1. Certificate and key ownership

| File | What it does | Who gets it |
|---|---|---|
| `ca.crt` | Public, self-signed development root CA certificate. It lets clients verify server certificates issued by this CA. | The SDK and browser trust stores, and optionally the WSL trust store. |
| `ca.key` | Private CA signing key. It can issue new certificates trusted by every client that trusts `ca.crt`. | **Only the developer's Linux/WSL certificate state directory.** Never stage it, mount it into a container, or commit it. |
| `localhost.crt` | Public TLS server certificate signed by the CA. Its Subject Alternative Names cover `localhost`, `127.0.0.1`, and `::1`. | The emulator. It presents this certificate during the TLS handshake. |
| `localhost.key` | Private key matching `localhost.crt`. It proves that the server controls the certificate. | The emulator, through a read-only mount. It is not a client trust anchor. |
| `webservice.pem` | Optional, separate OAuth application credential containing a self-signed certificate and its private key. | The web service reads the combined PEM. The identity emulator receives **only the public certificate**. |

The OAuth application certificate is not used for HTTPS or mutual TLS. Its private key signs **OAuth client assertions**; the TLS server key authenticates the **HTTPS endpoint**.

## 2. Generate the certificates in Linux or WSL

Save the following as `new-local-certificates.ps1` and run it with PowerShell 7.4 or later from the Linux filesystem:

```bash
pwsh -NoProfile -File ./new-local-certificates.ps1 -ClientName webservice
```

Omit `-ClientName webservice` if you only need HTTPS. The default state directory is `~/.local/share/webservice/tls-state`; use `-StateDirectory` to choose another private location outside the checkout. The script creates files with owner-only permissions, reuses existing matching and current pairs, and does not modify any trust store.

```powershell
#requires -Version 7.4
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

[CmdletBinding()]
param(
    [string]$StateDirectory = (Join-Path $HOME ".local/share/webservice/tls-state"),
    [ValidatePattern("^[a-z][a-z0-9-]{0,47}$")]
    [string]$ClientName
)

$ErrorActionPreference = "Stop"
if (-not $IsLinux) { throw "Run on Linux or WSL, on the Linux filesystem." }

$state = [IO.Path]::GetFullPath($StateDirectory)
$null = [IO.Directory]::CreateDirectory($state, [IO.UnixFileMode]"UserRead, UserWrite, UserExecute")

function Write-NewPem([string]$Path, [string]$Pem) {
    $options = [IO.FileStreamOptions]::new()
    $options.Mode = [IO.FileMode]::CreateNew
    $options.Access = [IO.FileAccess]::Write
    $options.UnixCreateMode = [IO.UnixFileMode]"UserRead, UserWrite"
    $writer = [IO.StreamWriter]::new($Path, $options)
    try { $writer.WriteLine($Pem) }
    finally { $writer.Dispose() }
}

function Test-CompletePair([string]$Certificate, [string]$PrivateKey) {
    $hasCertificate = [IO.File]::Exists($Certificate)
    $hasKey = [IO.File]::Exists($PrivateKey)
    if ($hasCertificate -xor $hasKey) {
        throw "Incomplete certificate/key pair: $Certificate and $PrivateKey."
    }
    return $hasCertificate
}

function Open-CurrentCertificate([string]$Certificate, [string]$PrivateKey) {
    $pair = [X509Certificate2]::CreateFromPemFile($Certificate, $PrivateKey)
    $utcNow = [DateTime]::UtcNow
    if (-not $pair.HasPrivateKey -or $pair.NotBefore.ToUniversalTime() -gt $utcNow -or
        $pair.NotAfter.ToUniversalTime() -le $utcNow) {
        $pair.Dispose()
        throw "Certificate is not currently usable: $Certificate. Replace it explicitly."
    }
    return $pair
}

function New-Request([string]$Subject, [RSA]$Key) {
    [CertificateRequest]::new($Subject, $Key, [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pkcs1)
}

$now = [DateTimeOffset]::UtcNow
$caCert = Join-Path $state "ca.crt"
$caKey = Join-Path $state "ca.key"
$serverCert = Join-Path $state "localhost.crt"
$serverKey = Join-Path $state "localhost.key"

if (-not (Test-CompletePair $caCert $caKey)) {
    if ([IO.File]::Exists($serverCert) -or [IO.File]::Exists($serverKey)) {
        throw "Server files exist without the CA pair. Restore it or use a new state directory."
    }
    $key = [RSA]::Create(3072)
    try {
        $request = New-Request "CN=Local Development CA" $key
        [void]$request.CertificateExtensions.Add([X509BasicConstraintsExtension]::new($true, $true, 0, $true))
        [void]$request.CertificateExtensions.Add([X509KeyUsageExtension]::new(
            [X509KeyUsageFlags]"KeyCertSign, CrlSign", $true))
        [void]$request.CertificateExtensions.Add([X509SubjectKeyIdentifierExtension]::new($request.PublicKey, $false))
        $root = $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddYears(5))
        try {
            Write-NewPem $caKey ($key.ExportPkcs8PrivateKeyPem())
            Write-NewPem $caCert ($root.ExportCertificatePem())
        }
        finally { $root.Dispose() }
    }
    finally { $key.Dispose() }
}

$issuer = Open-CurrentCertificate $caCert $caKey
try {
    if (-not (Test-CompletePair $serverCert $serverKey)) {
        $key = [RSA]::Create(2048)
        try {
            $request = New-Request "CN=localhost" $key
            $san = [SubjectAlternativeNameBuilder]::new()
            $san.AddDnsName("localhost")
            $san.AddIpAddress([Net.IPAddress]::Loopback)
            $san.AddIpAddress([Net.IPAddress]::IPv6Loopback)
            [void]$request.CertificateExtensions.Add($san.Build())
            [void]$request.CertificateExtensions.Add([X509BasicConstraintsExtension]::new($false, $false, 0, $true))
            [void]$request.CertificateExtensions.Add([X509KeyUsageExtension]::new(
                [X509KeyUsageFlags]"DigitalSignature, KeyEncipherment", $true))
            $usage = [OidCollection]::new()
            [void]$usage.Add([Oid]::new("1.3.6.1.5.5.7.3.1")) # TLS server authentication
            [void]$request.CertificateExtensions.Add([X509EnhancedKeyUsageExtension]::new($usage, $false))
            $start = $now.AddMinutes(-5)
            $end = $now.AddDays(365)
            $caStart = [DateTimeOffset]($issuer.NotBefore.ToUniversalTime())
            $caEnd = [DateTimeOffset]($issuer.NotAfter.ToUniversalTime())
            if ($start -lt $caStart) { $start = $caStart }
            if ($end -gt $caEnd) { $end = $caEnd }
            $leaf = $request.Create($issuer, $start, $end, [RandomNumberGenerator]::GetBytes(16))
            try {
                Write-NewPem $serverKey ($key.ExportPkcs8PrivateKeyPem())
                Write-NewPem $serverCert ($leaf.ExportCertificatePem())
            }
            finally { $leaf.Dispose() }
        }
        finally { $key.Dispose() }
    }
    (Open-CurrentCertificate $serverCert $serverKey).Dispose()
}
finally { $issuer.Dispose() }

if ($ClientName) {
    $clientPath = Join-Path $state "$ClientName.pem"
    if (-not [IO.File]::Exists($clientPath)) {
        $key = [RSA]::Create(2048)
        try {
            $request = New-Request "CN=Local OAuth $ClientName" $key
            $client = $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddDays(365))
            try {
                Write-NewPem $clientPath ($client.ExportCertificatePem() + "`n" + $key.ExportPkcs8PrivateKeyPem())
            }
            finally { $client.Dispose() }
        }
        finally { $key.Dispose() }
    }
    (Open-CurrentCertificate $clientPath $clientPath).Dispose()
}

Write-Host "Local certificate files are ready in $state. Trust only the public ca.crt."
```

The example creates a five-year RSA-3072 CA and an RSA-2048 server certificate valid for up to 365 days, capped by the CA's expiration. The private PEM files are **not passphrase-encrypted**; keep the directory on the Linux filesystem, restrict access, and use the CA only for local development.

## 3. Stage only the runtime inputs

Keep the CA signing key in the original state directory. Copy only the files needed at runtime into a second directory:

```bash
(
  set -eu
  umask 077
  state="$HOME/.local/share/webservice/tls-state"
  inputs="$HOME/.local/share/webservice/dev-inputs"

  mkdir -p "$inputs"
  install -m 0600 "$state/ca.crt" "$state/localhost.crt" "$state/localhost.key" "$inputs/"

  # Include this line only for certificate-backed OAuth.
  install -m 0600 "$state/webservice.pem" "$inputs/"
)
```

Bind-mount `dev-inputs` **read-only** into the SDK container at `/run/dev-inputs`. From there, mount only `localhost.crt` and `localhost.key` into the emulator. Map the emulator's runtime user so it can read those two files; don't make the private key world-readable. Read-only prevents modification, not disclosure, so don't mount the entire input directory into third-party containers.

Opening the Dev Container or building the web service doesn't need these files or a running emulator. The task that starts the emulator can require them on demand.

## 4. Configure trust where each client runs

**SDK container.** Keep the distribution's existing public roots and append `ca.crt` to a user-owned bundle, rather than modifying the container's system trust store. For example, in an Azure Linux SDK image with an existing `app` user:

```dockerfile
ENV SSL_CERT_FILE=/home/app/.local-dev-ca-bundle.crt
RUN install -m 0644 -o app -g app /etc/pki/tls/certs/ca-bundle.crt "$SSL_CERT_FILE"
```

Before starting the emulator and the web service, the startup task can update that bundle without root:

```bash
(
  set -eu
  bundle=$(mktemp "${SSL_CERT_FILE:?Configure SSL_CERT_FILE in the SDK image}.XXXXXX")
  trap 'rm -f -- "$bundle"' EXIT
  {
    cat /etc/pki/tls/certs/ca-bundle.crt
    printf '\n'
    cat /run/dev-inputs/ca.crt
  } > "$bundle"
  mv -f -- "$bundle" "$SSL_CERT_FILE"
)
```

Set `SSL_CERT_FILE` in the **SDK image or the service's launch environment**, not just in a separate startup task: a task's environment doesn't carry over to an independently launched service. SDKs that ignore `SSL_CERT_FILE` need the public CA in their own supported trust store.

**VS Code integrated browser on Windows.** The remote browser proxy lets the browser reach the Dev Container's `localhost`; it does not make the browser trust the CA. If organizational policy permits, enroll only your `ca.crt` in the Windows **Current User** root store. From WSL:

```bash
ca="$HOME/.local/share/webservice/tls-state/ca.crt"
certutil.exe -user -addstore Root "$(wslpath -w "$ca")"
```

Use **Browser: Open Integrated Browser** in the window attached to the Dev Container, with the remote proxy enabled. No port forwarding is needed for this layout. If tools running directly in WSL also need to trust the CA, configure the WSL distro's trust store separately; that does not make the container's loopback reachable from WSL.

## 5. Azure Double Entra example

Run an **Entra-enabled Azure Double build that supports an explicit certificate for `localhost`**. Run it in the SDK container's network namespace, for example as a nested rootless Podman service with `network_mode: host`. In that setup, **`host` means the SDK container**, not WSL or Windows.

Mount the two server files at `/run/emulator-tls/` inside the emulator. The relevant launch options are:

```bash
azure-double start \
  --authority-origin https://localhost:8443 \
  --portal-port 7400 \
  --host-certificate localhost=/run/emulator-tls/localhost.crt,/run/emulator-tls/localhost.key
```

The explicit override makes Azure Double serve the developer-supplied certificate for the TLS name `localhost` instead of its generated default leaf. Use `https://localhost:8443`, not `https://127.0.0.1:8443`: even though the supplied certificate contains loopback IP SANs, Azure Double's IP or no-SNI path can still select its generated default leaf.

The sign-in flow has three parts:

1. **Prepare the synthetic tenant.** Use Azure Double's local management API to register the test user, the web application's callback such as `http://localhost:8080/signin-oidc`, and the **public certificate** from `webservice.pem`. Point the web service's OIDC authority at `https://localhost:8443/<tenant-id>/v2.0`. Keep the unauthenticated management API on loopback; don't forward it.
2. **Redirect the browser over trusted HTTPS.** A visit to the web service at `http://localhost:8080/` redirects the browser to the Azure Double sign-in page. The browser verifies the HTTPS certificate against `ca.crt`. After synthetic sign-in, Azure Double returns the browser to the registered callback.
3. **Redeem the authorization code.** The web service reaches Azure Double's token endpoint over HTTPS, using the SDK's CA bundle for TLS verification. It signs an OAuth client assertion with the private key from `webservice.pem`; Azure Double verifies that assertion with the registered public certificate. The emulator's OIDC token-signing keys, published through JWKS, are separate from both the TLS server key and the OAuth client key.

The web service's HTTP port in this example is loopback-only. It doesn't need to use TLS just because the identity endpoint requires HTTPS.

## 6. Reuse the pattern for other emulators

- **Supply a server pair the emulator supports.** Bind-mount PEM files, or package just the server certificate and key in PKCS#12 if required. If the emulator can't serve a supplied certificate, it isn't a drop-in fit for this pattern.
- **Match the URL to the certificate and the network.** Use the name in the certificate's SAN and ensure the SDK and browser can reach that listener. Two containers on a bridge network do not share `localhost`; sharing the SDK's loopback here is deliberate.
- **Prefer separate server keys under the same CA.** That avoids handing the same private key to multiple emulators and makes leaf rotation independent. It does not create per-port identity: both certificates still identify `localhost`.
- **Rotate leaves without reinstalling trust.** Issue a new server pair under the same CA, restage it, and recreate the emulator so it reads the new files. When the CA itself changes, reissue the leaves and update each client's trust store. Never work around a trust or hostname mismatch by disabling verification.

</details>
