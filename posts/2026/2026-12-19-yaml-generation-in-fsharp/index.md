---
published: true
---

# Generate YAML in F# by Building a Tree

A workshop agenda can have a talk, a break, and another talk. Put them all in
one YAML mapping and you've got two `talk` keys. Use a sequence and each `talk`
gets its own mapping while the order stays intact. That's a decision about
data, not indentation.

The useful split is **F# values, then YAML nodes, then text**. Use F# to decide
what goes in the document. Let a renderer decide where the dashes and spaces go.

## Model the agenda, not the file

A talk has a title and a duration. A break has a length and an optional note.
A discriminated union makes those two cases explicit, and the `match` in
`activityYaml` says how each case appears in the file.

This example uses [Yzl 3.0.0-alpha.4](https://www.nuget.org/packages/Yzl/3.0.0-alpha.4),
an F# DSL for YAML. NuGet marks this prerelease as unlisted. The version is
pinned to reproduce the example, not as a recommendation for new projects.

Save this as `agenda.fsx`:

```fsharp
#r "nuget: Yzl, 3.0.0-alpha.4"

open Yzl

type Duration =
    | Minutes of int
    | OpenEnded

type Activity =
    | Talk of title: string * duration: Duration
    | Break of minutes: int * note: string option

let durationYaml = function
    | Minutes value -> "duration" .= value
    | OpenEnded -> "duration" .= "open-ended"

let activityYaml = function
    | Talk (title, duration) ->
        "talk" .= [
            "title" .= Str.DoubleQuoted title
            durationYaml duration
        ]
    | Break (minutes, note) ->
        "break" .= [
            "minutes" .= minutes
            for text in Option.toList note do
                "note" .= Str.DoubleQuoted text
        ]

let agenda = [
    Talk ("Latency: a field guide", Minutes 25)
    Break (5, None)
    Talk ("Open Q&A", OpenEnded)
    Break (15, Some "Bring a mug")
]

let document = Yzl.seq(List.map activityYaml agenda, name = "agenda")
let yaml = Yzl.render document
printfn "%s" yaml
```

Run it with `dotnet fsi --exec agenda.fsx`:

```yaml
agenda:
- talk:
    title: "Latency: a field guide"
    duration: 25
- break:
    minutes: 5
- talk:
    title: "Open Q&A"
    duration: open-ended
- break:
    minutes: 15
    note: "Bring a mug"
```

The `.=` operator builds a named node: an integer for `25`, a string for
`open-ended`, or a mapping when the value is a list of named fields. In this
fictional schema `duration` allows either an integer or the string
`open-ended`. Don't mix types if your consumer expects only one. `None`
produces no `note` key at all, which isn't the same as `note: null`. The
explicit quotes keep the colon and space in `"Latency: a field guide"` inside
the title.

One detail worth keeping: `name = "agenda"` makes the root key part of the
mapping, not a side effect of naming a variable. In this Yzl version,
`let document = Yzl.seq (List.map activityYaml agenda)` emits `document:`
instead. Renaming a binding shouldn't change a config file.

## Test the mapping and the output separately

When a break has no note, test that rule against the node directly. For the
rendered document, save the YAML block above as `agenda.expected.yml` next to
the script and compare against that file. Rendering two already-equal trees
with the same renderer doesn't independently check what it prints.

Append these checks to `agenda.fsx` and run the same command:

```fsharp
let assertEqual expected actual =
    if expected <> actual then
        failwithf "Expected:\n%A\nActual:\n%A" expected actual

assertEqual ("break" .= [ "minutes" .= 5 ]) (activityYaml (Break (5, None)))

let normalize (text: string) = text.Replace("\r\n", "\n").TrimEnd('\n')

let fixturePath = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "agenda.expected.yml")
let expectedYaml = System.IO.File.ReadAllText fixturePath
assertEqual (normalize expectedYaml) (normalize yaml)
```

The fixture catches changes in keys, order, and formatting. If only meaning
matters, parse the output with the consumer's YAML parser and assert the
values and types instead. That's also the test to write for arbitrary input
containing quotes, backslashes, or newlines.

Put the rules in the mapping. Render once, at the edge.
