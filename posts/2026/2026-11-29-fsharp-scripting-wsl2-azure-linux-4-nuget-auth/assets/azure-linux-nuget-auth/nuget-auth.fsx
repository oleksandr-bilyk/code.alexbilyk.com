// Set up NuGet authentication for an Azure Artifacts feed on Linux.
// Run this script with `dotnet fsi`. It uses an existing Azure CLI
// sign-in to request a short-lived Azure DevOps access token; it does not run `az login`.
// In WSL, if `az` resolves to the Windows Azure CLI launcher, WSL interoperability lets
// that launcher use the Windows sign-in. This script stays on Linux and reads the CLI's
// output; it does not copy the Windows login cache or require Python in WSL.
//
// Select a feed from NuGet.config in the working directory (or pass --config PATH).
// The script updates credentials in ~/.nuget/NuGet/NuGet.Config when missing or near expiry.
// A scheduled refresh can pass --source-key to run without the repository config.
// The token is stored in plaintext in that owner-only file. `--env-only` instead prints a
// shell export containing the token for the Azure Artifacts Credential Provider; do not log it.
// `status` only checks the stored token's expiry. This script does not configure npm.
//
// Core transforms arguments, token data, and XML in memory. Infra handles the environment,
// processes, clock, and files. main connects the two.

open System
open System.IO
open System.Text
open System.Text.Json
open System.Xml
open System.Xml.Linq

let fail message = raise (InvalidOperationException(message))

module Core =
    type Action =
        | Refresh
        | Status
        | PrintSourceKey
        | EnvironmentExport
        | Help

    type Options =
        { Action: Action
          ConfigPath: string option
          SourceKey: string option
          FeedUrl: string option
          Force: bool }

    let validateSourceKey (key: string) =
        if String.IsNullOrWhiteSpace(key) || Seq.exists Char.IsControl key then
            fail "NuGet source names must be nonempty and contain no control characters."
        key

    // NuGet config credentials are keyed by source name; the provider's environment format uses URLs.
    let parseArguments (arguments: string array) =
        let isValue (value: string) =
            not (String.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))

        let rec parseOptions options remaining =
            match remaining with
            | [] -> options
            | "status" :: rest when options.Action = Refresh -> parseOptions { options with Action = Status } rest
            | "source-key" :: rest when options.Action = Refresh -> parseOptions { options with Action = PrintSourceKey } rest
            | "--env-only" :: rest when options.Action = Refresh -> parseOptions { options with Action = EnvironmentExport } rest
            | "--config" :: value :: rest when isValue value -> parseOptions { options with ConfigPath = Some value } rest
            | "--source-key" :: value :: rest when isValue value ->
                parseOptions { options with SourceKey = Some (validateSourceKey value) } rest
            | "--feed-url" :: value :: rest when isValue value -> parseOptions { options with FeedUrl = Some value } rest
            | (("--config" | "--source-key" | "--feed-url") as optionName) :: _ -> fail $"Missing value for {optionName}"
            | "--refresh-only" :: rest -> parseOptions options rest
            | "--force" :: rest -> parseOptions { options with Force = true } rest
            | ("-h" | "--help") :: rest -> parseOptions { options with Action = Help } rest
            | value :: _ -> fail $"Unknown argument: {value}"

        let remaining =
            match Array.toList arguments with
            | "--" :: rest -> rest
            | values -> values
        let options =
            parseOptions
                { Action = Refresh; ConfigPath = None; SourceKey = None; FeedUrl = None; Force = false }
                remaining

        if options.FeedUrl.IsSome && options.Action <> EnvironmentExport then
            fail "--feed-url is only used with --env-only."

        if options.FeedUrl.IsSome && options.ConfigPath.IsSome then
            fail "Use either --feed-url or --config with --env-only, not both."

        options

    let isAzureArtifactsUrl (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, uri when uri.Scheme = Uri.UriSchemeHttps && uri.UserInfo = "" ->
            uri.IdnHost.Equals("pkgs.dev.azure.com", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".pkgs.visualstudio.com", StringComparison.OrdinalIgnoreCase)
        | _ -> false

    // Read the expiry claim from the token payload, if available. This does not verify its signature.
    let expiration (token: string) =
        try
            let parts = token.Split('.')
            if parts.Length < 2 then
                None
            else
                let payload = parts[1].Replace('-', '+').Replace('_', '/')
                let padded = payload + String('=', (4 - payload.Length % 4) % 4)
                let json = Convert.FromBase64String(padded) |> Encoding.UTF8.GetString
                use document = JsonDocument.Parse(json)
                match document.RootElement.TryGetProperty("exp") with
                | true, value when value.ValueKind = JsonValueKind.Number ->
                    let success, expires = value.TryGetInt64()
                    if success then Some expires else None
                | _ -> None
        with
        | :? FormatException
        | :? JsonException
        | :? InvalidOperationException -> None

    let validateToken now token =
        if String.IsNullOrWhiteSpace(token) then
            fail "Azure CLI returned an empty Azure DevOps token"
        match expiration token with
        | Some expires when expires <= now -> fail "Azure CLI returned an expired Azure DevOps token"
        | expires -> expires

    let formatLifetime now expires =
        expires
        |> Option.map (fun value -> $", valid for {max 0L ((value - now) / 60L)} minutes")
        |> Option.defaultValue ""

    let renderEnvironmentExport url (token: string) =
        let endpoints = [ {| endpoint = url; username = "AzureDevOps"; password = token |} ]
        let json = JsonSerializer.Serialize({| endpointCredentials = endpoints |})
        let quoted = "'" + json.Replace("'", "'\\''") + "'"
        $"export VSS_NUGET_EXTERNAL_FEED_ENDPOINTS={quoted}"

    // Parse bytes so the XML reader can detect the encoding of an existing config.
    let parseConfig configPath (contents: byte array) =
        use stream = new MemoryStream(contents, false)
        let settings = XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null)
        use reader = XmlReader.Create(stream, settings)
        let document = XDocument.Load(reader, LoadOptions.PreserveWhitespace)
        if isNull document.Root || document.Root.Name <> XName.Get "configuration" then
            fail $"NuGet configuration must have a <configuration> root: {configPath}"
        document

    let selectSource requestedKey configPath contents =
        let document = parseConfig configPath contents
        let readEntries sectionName =
            match document.Root.Element(XName.Get sectionName) with
            | null -> Map.empty
            | section ->
                section.Elements()
                |> Seq.fold (fun entries element ->
                    let key = element.Attribute(XName.Get "key")
                    let value = element.Attribute(XName.Get "value")
                    match element.Name.LocalName, key, value with
                    | "clear", _, _ -> Map.empty
                    | "remove", key, _ when not (isNull key) -> Map.remove key.Value entries
                    | "add", key, value when not (isNull key || isNull value) -> Map.add key.Value value.Value entries
                    | _ -> entries) Map.empty

        let disabledSources = readEntries "disabledPackageSources"
        let candidates =
            readEntries "packageSources"
            |> Map.toList
            |> List.filter (fun (key, url) ->
                let disabled =
                    Map.tryFind key disabledSources
                    |> Option.exists (fun value -> value.Equals("true", StringComparison.OrdinalIgnoreCase))
                not disabled && isAzureArtifactsUrl url && (Option.isNone requestedKey || requestedKey = Some key))

        match requestedKey, candidates with
        | _, [ key, url ] -> validateSourceKey key, url
        | Some key, [] -> fail $"No enabled HTTPS Azure Artifacts source named '{key}' in {configPath}."
        | None, [] -> fail $"No enabled HTTPS Azure Artifacts sources found in {configPath}."
        | _ -> fail $"Multiple Azure Artifacts sources in {configPath}; select one with --source-key KEY."

    // NuGet encodes source names such as "My Feed" in credential element names.
    let credentialElementName key = XName.Get(XmlConvert.EncodeLocalName(key))

    // Edit a fresh XML document in memory and return new bytes. The input is never modified.
    let updateCredentials keys (token: string) configPath currentContents =
        let getOrAddElement (name: XName) (parent: XElement) =
            match parent.Element(name) with
            | null ->
                let element = XElement(name)
                parent.Add(element)
                element
            | element -> element

        let sourceCredentials (source: XElement) =
            source.Elements(XName.Get "add")
            |> Seq.filter (fun entry ->
                match entry.Attribute(XName.Get "key") with
                | null -> false
                | attribute -> [ "Username"; "Password"; "ClearTextPassword" ] |> List.contains attribute.Value)
            |> Seq.toList

        let document =
            match currentContents with
            | Some contents -> parseConfig configPath contents
            | None ->
                let declaration = XDeclaration("1.0", "utf-8", null)
                let root = XElement(XName.Get "configuration")
                XDocument(declaration, [| box root |])
        let credentials = getOrAddElement (XName.Get "packageSourceCredentials") document.Root
        for key in keys do
            let source = getOrAddElement (credentialElementName key) credentials
            for entry in sourceCredentials source do
                entry.Remove()
            source.Add(XElement(XName.Get "add", XAttribute(XName.Get "key", "Username"), XAttribute(XName.Get "value", "AzureDevOps")))
            source.Add(XElement(XName.Get "add", XAttribute(XName.Get "key", "ClearTextPassword"), XAttribute(XName.Get "value", token)))

        use buffer = new MemoryStream()
        let settings =
            XmlWriterSettings(
                Encoding = UTF8Encoding(false),
                Indent = false,
                NewLineHandling = NewLineHandling.None
            )
        do
            use writer = XmlWriter.Create(buffer, settings)
            document.Save(writer)
        buffer.ToArray()

    let storedExpirations keys configPath contents =
        let document = parseConfig configPath contents
        let credentials = document.Root.Element(XName.Get "packageSourceCredentials")
        let tokenExpiration key =
            let source = if isNull credentials then null else credentials.Element(credentialElementName key)
            if isNull source then
                None
            else
                source.Elements(XName.Get "add")
                |> Seq.tryFind (fun entry ->
                    let attribute = entry.Attribute(XName.Get "key")
                    not (isNull attribute) && attribute.Value = "ClearTextPassword")
                |> Option.bind (fun entry ->
                    match entry.Attribute(XName.Get "value") with
                    | null -> None
                    | attribute -> expiration attribute.Value)
        keys |> List.map (fun key -> key, tokenExpiration key)

    let hasFreshCredentials keys configPath refreshBefore currentContents =
        currentContents
        |> Option.exists (fun contents ->
            storedExpirations keys configPath contents
            |> List.forall (fun (_, expiry) -> expiry |> Option.exists (fun value -> value > refreshBefore)))

    // Evaluate the stored tokens at the supplied time. This does not verify feed access.
    let checkStatus keys configPath now contents =
        let results =
            storedExpirations keys configPath contents
            |> List.map (fun (key, expiry) ->
                match expiry with
                | None -> false, sprintf "BROKEN: %s: token missing or expiration unavailable" key
                | Some expires when expires <= now -> false, sprintf "BROKEN: %s: token expired" key
                | Some expires -> true, sprintf "OK: %s: token valid for %d minutes" key ((expires - now) / 60L))
        let exitCode = if results |> List.forall fst then 0 else 1
        List.map snd results, exitCode

module Infra =
    open System.Diagnostics

    let getConfigPath () =
        let home =
            match Environment.GetEnvironmentVariable("HOME") with
            | null | "" -> Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            | value -> value
        Path.Combine(home, ".nuget", "NuGet", "NuGet.Config")

    let utcNow () = DateTimeOffset.UtcNow.ToUnixTimeSeconds()

    let unixFileMode (path: string) =
        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

    let readConfigBytes configPath =
        if File.Exists(configPath) then Some(File.ReadAllBytes(configPath)) else None

    let rejectSymlink configPath =
        let info = FileInfo(configPath)
        if not (isNull info.LinkTarget) then
            fail $"Refusing to replace symlink: {configPath}"

    // All worktrees share this lock. Keep it through the freshness check, token request, and write.
    let withRefreshLock (configPath: string) refresh =
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)) |> ignore
        let lockPath = Path.Combine(Path.GetDirectoryName(configPath), ".azure-artifacts-nuget-auth.lock")
        use lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite)
        unixFileMode lockPath
        let timer = Stopwatch.StartNew()
        let rec acquire () =
            try
                lockStream.Lock(0L, 1L)
            with :? IOException as error when error.HResult = 11 -> // Linux EAGAIN: another process holds the lock.
                if timer.ElapsedMilliseconds >= 30_000L then
                    fail "Another NuGet credential refresh is still running; retry after it finishes."
                System.Threading.Thread.Sleep(100)
                acquire ()
        acquire ()
        try
            rejectSymlink configPath
            refresh (readConfigBytes configPath)
        finally
            lockStream.Unlock(0L, 1L)

    // Replace the config only after the new contents are written and flushed.
    let writeCredentials (configPath: string) (contents: byte array) =
        let tempPath = Path.Combine(Path.GetDirectoryName(configPath), $".NuGet.Config.{Guid.NewGuid():N}")
        try
            use stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            unixFileMode tempPath
            stream.Write(contents, 0, contents.Length)
            stream.Flush(true)
            File.Move(tempPath, configPath, true)
        finally
            if File.Exists(tempPath) then
                File.Delete(tempPath)

    let reportStatus configPath (checkConfig: int64 -> byte array -> string list * int) =
        match readConfigBytes configPath with
        | None -> fail $"NuGet configuration not found: {configPath}"
        | Some contents ->
            let messages, exitCode = checkConfig (utcNow ()) contents
            for message in messages do
                printfn "%s" message
            exitCode

    let resolveExecutable (name: string) =
        let candidates =
            if Path.IsPathRooted(name) || name.Contains(Path.DirectorySeparatorChar) then
                [ name ]
            else
                Environment.GetEnvironmentVariable("PATH").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                |> Array.map (fun directory -> Path.Combine(directory, name))
                |> Array.toList
        candidates
        |> List.tryFind (fun path ->
            if not (File.Exists(path)) then
                false
            else
                try
                    (File.GetUnixFileMode(path) &&& UnixFileMode.UserExecute) <> enum<UnixFileMode> 0
                    || (File.GetUnixFileMode(path) &&& UnixFileMode.GroupExecute) <> enum<UnixFileMode> 0
                    || (File.GetUnixFileMode(path) &&& UnixFileMode.OtherExecute) <> enum<UnixFileMode> 0
                with
                | :? PlatformNotSupportedException -> true)

    // Use AZ_CLI or the first executable `az` on PATH. The Windows CLI launcher crosses into
    // Windows when it starts its bundled executable; F# just starts the launcher and reads stdout.
    let runAzureCli arguments captureOutput =
        let configured = Environment.GetEnvironmentVariable("AZ_CLI")
        let executable = if String.IsNullOrEmpty(configured) then "az" else configured
        let path =
            match resolveExecutable executable with
            | Some value -> value
            | None -> fail "Azure CLI not found; install it or set AZ_CLI to its executable path"
        let startInfo = ProcessStartInfo(path, UseShellExecute = false, RedirectStandardOutput = captureOutput)
        for argument in arguments do
            startInfo.ArgumentList.Add(argument)
        use childProcess = new Process(StartInfo = startInfo)
        if not (childProcess.Start()) then
            fail "Failed to start Azure CLI"
        let output = if captureOutput then childProcess.StandardOutput.ReadToEnd() else ""
        childProcess.WaitForExit()
        if childProcess.ExitCode <> 0 then
            fail $"Azure CLI failed (exit {childProcess.ExitCode}); check its login and feed access."
        output.Trim()

    // Reuse the CLI's current session and request a token for Azure DevOps, not Azure management.
    let getAzureDevOpsToken () =
        let adoResource = "499b84ac-1321-427f-aa17-267ca6975798"
        runAzureCli [ "account"; "show"; "--output"; "none" ] false |> ignore
        runAzureCli
            [ "account"; "get-access-token"; "--resource"; adoResource; "--query"; "accessToken"; "--output"; "tsv" ]
            true

let main () =
    let options = Core.parseArguments fsi.CommandLineArgs[1..]
    let readSource () =
        let configPath = defaultArg options.ConfigPath "NuGet.config"
        File.ReadAllBytes(configPath) |> Core.selectSource options.SourceKey configPath
    let sourceKey () =
        match options.SourceKey, options.ConfigPath with
        | Some key, None -> key
        | _ -> readSource () |> fst

    match options.Action with
    | Core.Help ->
        let command = "dotnet fsi nuget-auth.fsx --"
        printfn $"Usage: {command} [status | source-key] [--config PATH] [--source-key KEY] [--force]"
        printfn $"       {command} --env-only [--config PATH] [--source-key KEY]"
        printfn $"       {command} --env-only --feed-url URL"
        0
    | Core.PrintSourceKey ->
        let key, _ = readSource ()
        printfn "%s" key
        0
    | Core.Status ->
        let key = sourceKey ()
        let configPath = Infra.getConfigPath ()
        let checkConfig = Core.checkStatus [ key ] configPath
        Infra.reportStatus configPath checkConfig
    | Core.EnvironmentExport ->
        let url =
            match options.FeedUrl with
            | Some url when Core.isAzureArtifactsUrl url -> url
            | Some _ -> fail "--feed-url must be an HTTPS Azure Artifacts endpoint."
            | None -> readSource () |> snd
        let token = Infra.getAzureDevOpsToken ()
        Core.validateToken (Infra.utcNow ()) token |> ignore
        printfn "%s" (Core.renderEnvironmentExport url token)
        0
    | Core.Refresh ->
        let key = sourceKey ()
        let configPath = Infra.getConfigPath ()
        Infra.withRefreshLock configPath (fun currentContents ->
            let refreshBefore = Infra.utcNow () + 600L
            if not options.Force && Core.hasFreshCredentials [ key ] configPath refreshBefore currentContents then
                Infra.unixFileMode configPath
                printfn "NuGet credentials have more than 10 minutes remaining; refresh skipped."
            else
                let token = Infra.getAzureDevOpsToken ()
                let expires = Core.validateToken (Infra.utcNow ()) token
                let updateConfig = Core.updateCredentials [ key ] token configPath
                currentContents |> updateConfig |> Infra.writeCredentials configPath
                let lifetime = Core.formatLifetime (Infra.utcNow ()) expires
                printfn "Updated %s for %s%s." configPath key lifetime
            0)

try
    main () |> exit
with
| error ->
    eprintfn "NuGet authentication failed: %s" error.Message
    exit 1
