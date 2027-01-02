---
title: Spruit
_layout: landing
---

<div class="home">
<section class="hero">
<div>
<h1 id="spruit">Spruit</h1>
<p class="tagline"><span>Multiple sources.</span> <span>One continuous stream.</span></p>
</div>
<div>
<p class="lede">A client library for .NET and Rust. It will read each partition of an Azure event hub as one continuous stream: old events from the files that <a href="https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview">Event Hubs Capture</a> writes to storage, as far back as they go, and recent ones live from the hub. The switch between the two will be automatic, with a check each time.</p>
<p class="stage"><strong>Early development.</strong> Nothing is released yet, and Spruit has no public way yet to read from Azure. A program can read one Capture file. In both libraries, a first version of the reader of a partition is <a href="#today-title">built inside</a>, and not public yet.</p>
</div>
</section>

<!-- The stream model: one drawing, nine ideas to choose from. A filled event is one that a program can read from main today. A solid line
     is for what is built inside both libraries, and a dashed one for what is planned.
     ModelTests in docs/site/Spruit.Docs.Tests checks the nine ideas against assets/README.md. -->
<section class="model" aria-labelledby="model-title">
<div class="model-head">
<h2 id="model-title">One partition as one stream</h2>
<ul class="key">
<li><span class="sw sw-today"></span>usable from <code>main</code> today</li>
<li><span class="sw sw-built"></span>built, not yet exposed</li>
<li><span class="sw"></span>planned</li>
</ul>
</div>
<p class="sr-only">Drawing: a lane of events that runs from left to right. On the left, the old events lie in several Capture files in storage. The events of one of these files are filled: a program can read one such file today, from a local disk or from its bytes. On the right, the recent events come live from the hub. Between the two is the seam, where Spruit checks that the last event from the files is also the first one from the hub. All of this has solid lines: a first version of the partition's reader is built inside both libraries, and has no public API yet. What is planned is dashed, such as groups of partitions and their merge. The choices below explain nine ideas of the stream model.</p>
<div class="lane" aria-hidden="true">
<div class="lbl lbl-archive">
<img class="glyph only-light" src="../../../assets/docs-icons/archive-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/archive-24-dark.svg" alt="" width="24" height="24">
<span>Capture files in storage</span>
</div>
<div class="lbl lbl-seam"><img class="glyph only-light" src="../../../assets/docs-icons/seam-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/seam-24-dark.svg" alt="" width="24" height="24"></div>
<div class="lbl lbl-live">
<img class="glyph only-light" src="../../../assets/docs-icons/live-stream-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/live-stream-24-dark.svg" alt="" width="24" height="24">
<span>Live from the hub</span>
</div>
<div class="ghost ghost-a"></div>
<div class="trk trk-archive">
<span class="file"><i class="ev"></i><i class="ev"></i><i class="ev"></i><i class="ev opt"></i></span>
<span class="file file-cp"><i class="ev"></i><i class="ev"></i><i class="ev cp"></i><span class="note note-up note-cp">a saved position</span></span>
<span class="file file-today"><i class="ev"></i><i class="ev"></i><i class="ev"></i><i class="ev opt"></i><i class="ev opt"></i><span class="note note-today">one local file</span></span>
<span class="file file-last"><i class="ev"></i><i class="ev opt"></i><i class="ev same"></i></span>
</div>
<div class="trk trk-seam">
<span class="gapmark"></span>
<span class="note note-up note-seam">read twice, delivered once</span>
<span class="note note-up note-gap">in doubt: a gap item</span>
</div>
<div class="trk trk-live">
<i class="ev same"></i><i class="ev"></i><i class="ev"></i><i class="ev opt"></i><i class="ev"></i><i class="ev opt"></i>
<span class="wm"><span class="note note-wm">watermark</span></span>
<span class="note note-others">other partitions</span>
</div>
<div class="out"><span class="join"></span></div>
<div class="ghost ghost-b"></div>
</div>
<div class="chips" role="radiogroup" aria-labelledby="choose-idea">
<span class="sr-only" id="choose-idea">The stream model: choose an idea</span>
<label class="chip"><input type="radio" name="idea" value="partition"><img class="glyph only-light" src="../../../assets/docs-icons/partition-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/partition-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Partition</span></label>
<label class="chip"><input type="radio" name="idea" value="archive"><img class="glyph only-light" src="../../../assets/docs-icons/archive-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/archive-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Files</span></label>
<label class="chip"><input type="radio" name="idea" value="seam" checked><img class="glyph only-light" src="../../../assets/docs-icons/seam-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/seam-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Seam</span></label>
<label class="chip"><input type="radio" name="idea" value="live"><img class="glyph only-light" src="../../../assets/docs-icons/live-stream-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/live-stream-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Live stream</span></label>
<label class="chip"><input type="radio" name="idea" value="gap"><img class="glyph only-light" src="../../../assets/docs-icons/gap-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/gap-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Gap</span></label>
<label class="chip"><input type="radio" name="idea" value="checkpoint"><img class="glyph only-light" src="../../../assets/docs-icons/checkpoint-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/checkpoint-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Checkpoint</span></label>
<label class="chip"><input type="radio" name="idea" value="group"><img class="glyph only-light" src="../../../assets/docs-icons/group-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/group-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Partition group</span></label>
<label class="chip"><input type="radio" name="idea" value="merge"><img class="glyph only-light" src="../../../assets/docs-icons/merge-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/merge-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Merge</span></label>
<label class="chip"><input type="radio" name="idea" value="watermark"><img class="glyph only-light" src="../../../assets/docs-icons/watermark-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/watermark-24-dark.svg" alt="" width="24" height="24"><span class="chip-name">Watermark</span></label>
</div>
<div class="panels" aria-live="polite">
<p class="panel" data-idea="partition"><strong>Partition.</strong> An independent lane of events in an event hub. Inside both libraries, a first version of the reader reads one as one continuous stream. It isn't public yet. <span class="pill pill-built">Built, not yet exposed</span> <a href="../../design/reader.md">The reader's design</a></p>
<p class="panel" data-idea="archive"><strong>Files.</strong> Stored event history: the files that Event Hubs Capture writes to storage. A program can read one such file today, from a local disk or from its bytes. Inside both libraries, the reader also gets a partition's files from storage. The reader isn't public yet. <span class="pill pill-built">Built, not yet exposed</span> <a href="../../design/reader.md">The reader's design</a></p>
<p class="panel" data-idea="seam"><strong>Seam.</strong> The join between the files and the live stream. Once it has delivered an event, the reader looks for the last one at each switch. If that event is there, Spruit normally takes the stream as unbroken. If only its offset differs, a gap item normally says that the match is unproven. A completed switch after the first event also puts an item in the stream, which a program may ignore. This isn't public yet. <span class="pill pill-built">Built, not yet exposed</span> <a href="../../design/reader.md">The reader's design</a></p>
<p class="panel" data-idea="live"><strong>Live stream.</strong> The incoming event feed: recent events. Inside both libraries, the reader gets them from the hub over AMQP. It isn't public yet. <span class="pill pill-built">Built, not yet exposed</span> <a href="../../design/reader.md">The reader's design</a></p>
<p class="panel" data-idea="gap"><strong>Gap.</strong> A known or possible break in continuity. If the reader notices one where it goes on, it puts a gap item into the stream, with the reason, or the read ends with an error. Some losses cannot be noticed. This isn't public yet. <span class="pill pill-built">Built, not yet exposed</span> <a href="../../design/invariants.md">What the reader can notice</a></p>
<p class="panel" data-idea="checkpoint"><strong>Checkpoint.</strong> A saved consumer position. It doesn't record which source the last event came from, so one checkpoint serves the files and the hub. Inside both libraries, a read can start from a checkpoint that names an event, and each batch of events gives one. Before its first event, a read can say where a later one would begin. Neither library can store checkpoints yet. <span class="pill">Partly built, not yet exposed</span> <a href="../../design/coordination.md">Coordination and checkpoints</a></p>
<p class="panel" data-idea="group"><strong>Partition group.</strong> A set of partitions merged into one stream. They may come from several hubs, namespaces and subscriptions. <span class="pill">Planned, after the reader</span> <a href="../../design/groups-and-merge.md">Partition groups and merge</a></p>
<p class="panel" data-idea="merge"><strong>Merge.</strong> Multiple inputs joined into one. A replay of the same events from the same checkpoints will give the same order, unless the group carried on without a stalled partition. <span class="pill">Planned, after the reader</span> <a href="../../design/groups-and-merge.md">Partition groups and merge</a></p>
<p class="panel" data-idea="watermark"><strong>Watermark.</strong> A progress boundary in event time. In a merged stream, watermarks will decide when an event may be released, never the order, unless the group carried on without a stalled partition. <span class="pill">Planned, after the reader</span> <a href="../../design/groups-and-merge.md">Partition groups and merge</a></p>
</div>
</section>

<section class="today" aria-labelledby="today-title">
<div class="today-text">
<h2 id="today-title">Where Spruit stands</h2>
<ol class="road">
<li class="done"><strong>Usable today</strong> <span>Spruit reads the events of one Capture file: from a local disk, one block at a time, or from bytes that your program has, such as a download. If Spruit finds a fault in the file, the events that it could read before the fault come first, then an error that says what is wrong and which event came out last, if any did. Spruit can also read the identifier and the number that a sender gave an event, if it has them in <a href="../../../spec/envelopes.md">this format</a>. It also numbers the events that your own program sends.</span></li>
<li class="built"><strong>Built, not yet exposed</strong> <span>In .NET, a first version of the reader reads a partition's Capture files from storage and goes on to the live hub, in one stream. If the hub no longer has the read's last event, it can go back to the files. It can start at the earliest event, at a sequence number, at a time, at or after an offset, at the newest event, or from a checkpoint. An earlier version passed <a href="../../../spikes/results/first-read-run.md">one run on Azure</a> from the earliest event, with one small hub. What we have added since has met only our own tests.</span> <span>In Rust, a first version also reads a partition's files from storage and goes on to the live hub. It can start at the same places as in .NET. If the link to the hub breaks and the hub no longer has the read's last event, it can go back to the files. Earlier versions have read files in <a href="../../../spikes/results/rust-first-read-run.md">one run on Azure</a>, and both from the hub alone and from files on into the hub in <a href="../../../spikes/results/rust-second-read-run.md">another</a>. What we have added since has met only our own tests. None of this is public yet. <a href="../../../ROADMAP.md#where-to-start">The roadmap has each part</a>.</span></li>
<li><strong>Next</strong> <span>In Rust, a read of files and hub that goes on looking for its start at a sequence number after a failed request.</span></li>
<li><strong>Later</strong> <span>A reader of a partition that programs can use, sending events, and merged partitions.</span></li>
</ol>
<p class="small">No packages yet: build from <code>main</code>. <a href="samples/read-file.md">Run this example</a> · <a href="../../../ROADMAP.md#where-to-start">How far each part is</a> · <a href="../../../ROADMAP.md">Roadmap</a></p>
</div>
<div class="code">
<div class="tabs" role="radiogroup" aria-label="Language of the example">
<label class="tab"><input type="radio" name="lang" value="csharp" checked><span>C#</span></label>
<label class="tab"><input type="radio" name="lang" value="fsharp"><span>F#</span></label>
<label class="tab"><input type="radio" name="lang" value="rust"><span>Rust</span></label>
</div>

<div class="sample" data-lang="csharp" data-name="C#">

[!code-csharp[](../../../dotnet/samples/Spruit.Samples/ReadFile.cs#print-events)]

</div>

<div class="sample" data-lang="fsharp" data-name="F#">

[!code-fsharp[](../../../dotnet/samples/Spruit.Samples.FSharp/ReadFile.fs#print-events)]

</div>

<div class="sample" data-lang="rust" data-name="Rust">

[!code-rust[](../../../rust/crates/spruit-eventhubs/examples/read_file.rs#print-events)]

</div>

</div>
</section>

<nav class="sections" aria-label="What each section holds">
<ul>
<li><a href="guide/index.md">Guide</a><p>So far: how to evaluate Spruit, what it promises about delivery, and the limits of reading a Capture file. The rest comes with the reader of a partition.</p></li>
<li><a href="samples/index.md">Samples</a><p>Small programs in C#, F# and Rust that read a Capture file.</p></li>
<li><a href="../../design/README.md">Concepts</a><p>The design: goals, invariants, <a href="../../design/reader.md">the reader</a>, merge and coordination.</p></li>
<li><a href="../../../spec/README.md">Specification</a><p>The exact rules for both implementations; being written.</p></li>
<li><a href="../../decisions/README.md">Decisions</a><p>Each design decision, with its reasoning.</p></li>
<li><a href="api/index.md">API reference</a><p>Built from <code>main</code>: so far, reading one Capture file, reading the identifier and the number that a sender gave an event, and numbering the events that a program sends.</p></li>
</ul>
</nav>

<div class="closing">
<p><strong>What Spruit is for.</strong> It will join a hub's recent events with the older ones in the files, check each join, and merge partitions into one order. We plan that it also sends events, with an identifier and a counter in each. <a href="../../design/why-spruit.md">Why Spruit</a></p>
<p>Source, issues and pull requests: <a href="https://github.com/pcshrosbree/spruit">Spruit on GitHub</a></p>
</div>
</div>
