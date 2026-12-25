// The drawing of the reader's five states, on the page docs/design/reader.md. conceptual.extension.js puts it
// in place of that page's comment "states-lane", so GitHub, which has none of the site's styles, shows the page
// without the drawing's loose labels. The list on the page has each state's whole rule. ModelTests in
// docs/site/Spruit.Docs.Tests checks that the names here are the list's, in its order, and that each sentence
// here is in the rule of its state.
//
// {{name}} stands for a documentation glyph, in its light and its dark version.
var html = [
  '<div class="model model-states">',
  '  <p class="sr-only">Drawing: a lane of events that runs from left to right, all of it dashed because it is a design. On the left, the old events lie in Capture files. On the right, the recent events come live from the hub. Between the two is the seam. The five states below are places on this lane: seeking finds the start in a blob or on the hub, files reads the blobs, the seam check is at the seam, live reads the hub, and back to the files leads from the hub to the blobs again.</p>',
  '  <div class="lane" aria-hidden="true">',
  '    <div class="lbl lbl-archive">',
  '      {{archive}}',
  '      <span>Capture files</span>',
  '    </div>',
  '    <div class="lbl lbl-seam">',
  '      {{seam}}',
  '    </div>',
  '    <div class="lbl lbl-live">',
  '      {{live-stream}}',
  '      <span>The hub, over AMQP</span>',
  '    </div>',
  '    <div class="ghost ghost-a"></div>',
  '    <div class="trk trk-archive">',
  '      <span class="file"><i class="ev"></i><i class="ev"></i><i class="ev opt"></i></span>',
  '      <span class="file file-start"><i class="ev"></i><i class="ev start"></i><i class="ev"></i><span class="note note-up note-start-a">a blob and record</span></span>',
  '      <span class="file file-last"><i class="ev"></i><i class="ev opt"></i><i class="ev same"></i></span>',
  '    </div>',
  '    <div class="trk trk-seam">',
  '      <span class="note note-up note-seam">read twice, delivered once</span>',
  '    </div>',
  '    <div class="trk trk-live">',
  '      <i class="ev same"></i><i class="ev"></i><i class="ev start"></i><i class="ev opt"></i><i class="ev"></i>',
  '      <span class="note note-up note-start-b">or a live position</span>',
  '    </div>',
  '    <div class="out"></div>',
  '    <div class="back"><span class="note note-back">the reverse seam check</span></div>',
  '  </div>',
  '  <div class="chips" role="radiogroup" aria-labelledby="choose-state">',
  '    <span class="sr-only" id="choose-state">The states: choose one to see it on the lane</span>',
  '    <label class="chip"><input type="radio" name="state" value="1" checked><span class="num">1</span><span class="chip-name">Seeking</span></label>',
  '    <label class="chip"><input type="radio" name="state" value="2"><span class="num">2</span><span class="chip-name">Files</span></label>',
  '    <label class="chip"><input type="radio" name="state" value="3"><span class="num">3</span><span class="chip-name">Seam check</span></label>',
  '    <label class="chip"><input type="radio" name="state" value="4"><span class="num">4</span><span class="chip-name">Live</span></label>',
  '    <label class="chip"><input type="radio" name="state" value="5"><span class="num">5</span><span class="chip-name">Back to the files</span></label>',
  '  </div>',
  '  <div class="panels" aria-live="polite">',
  '    <p class="panel" data-state="1"><strong>Seeking.</strong> Resolve the requested start to a blob and record, or to a live position.</p>',
  '    <p class="panel" data-state="2"><strong>Files.</strong> Read blobs in time order. Decode and emit their events.</p>',
  '    <p class="panel" data-state="3"><strong>Seam check.</strong> Open AMQP at the last delivered event, inclusive, and verify the overlap: the first event returned must be that same event.</p>',
  '    <p class="panel" data-state="4"><strong>Live.</strong> Receive over AMQP.</p>',
  '    <p class="panel" data-state="5"><strong>Back to the files.</strong> The reader looks for the last delivered event in the blobs, the reverse seam check.</p>',
  '  </div>',
  '  <p class="model-foot">The list below has each state\'s whole rule.</p>',
  '</div>',
].join('\n');

// root is the way from the page to the site's root, such as "../".
exports.html = function (root) {
  return html.replace(/\{\{([a-z-]+)\}\}/g, function (all, name) {
    function image(theme, end) {
      return '<img class="glyph only-' + theme + '" src="' + root + 'brand/docs-icons/' + name + '-24' + end + '.svg" alt="" width="24" height="24">';
    }
    return image('light', '') + image('dark', '-dark');
  });
};
