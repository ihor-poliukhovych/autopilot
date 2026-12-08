import sys, os, re
sys.argv = [sys.argv[0], sys.argv[1]]
import build as B
from build import P, O, Q, I, DZ, L, MORE, bar, shot, changes, page, before_after

D = B.D
S = os.path.dirname(os.path.abspath(__file__))

# styles of the state lists (taken from the earlier pages), without the rules that the app-exact ones above replace
skip = re.compile(r'^(:root|\*|body|\.wrap|\.toc|\.intro|h2|\.cap|\.fig|\.mk|\.mi|\.chg|\.keepnote|\.bt|\.seg|\.menu|\.screen|\.hdr|\.logo|\.ntabs|\.dict|ol\.rules|\.keep\b|\.new|\.code|\.lead|s )')
extra = []
for f in ('base.css', 'extra.css'):
    for line in open(os.path.join(S, f), encoding='utf-8'):
        if line.strip() and not skip.match(line.strip()) and not line.startswith('/*') and not line.startswith('  '):
            extra.append(line.rstrip())
B.EXTRA_CSS = '\n' + '\n'.join(extra) + '\n.nb .pill { flex: none; }\n'

ip = open(os.path.join(S, 'inbox-pool.src.html'), encoding='utf-8').read()
def cut(src, a, b):
    i = src.index(a); j = src.index(b, i)
    return src[i:j]
INBOX_STATES = cut(ip, '<h2 id="inbox-states">', '<!-- ================= INBOX PAGE')
POOL_STATES = cut(ip, '<h2 id="pool-states">', '<!-- ================= POOL PAGE')
POOL_WORDS = cut(ip, '<h2 id="words">', '<h2>Open questions for you</h2>')
OPEN_Q = cut(ip, '<h2>Open questions for you</h2>', '</div>\n<script>')
STATES_LINK = '<p class="keep"><b>Every state of the bar</b> (21 states, the ⋯ menu, the names) is on <a class="a" href="task-pipeline.html">Task panel: every state</a>; it is the same bar on the Task, Pipeline and System diff tabs.</p>'

# ================= TASK TAB =================
T = 'before-task-panel.jpg'
page('page-task.html', 'Task tab (Tasks page, a task selected)',
 'Your screenshot on top. Below, the same screenshot with patches only where a button changes (dashed outline). Everything else is untouched.',
 before_after(T, [
   dict(box=(1330, 199, 50, 22)),                                                     # Close link above the panel
   dict(box=(1214, 234, 142, 24), align='r', html=I('↗', 'Open in a new tab') + I('✕', 'Close the panel')),
   dict(box=(898, 321, 30, 28), html=I('✎', 'Edit the task'), at=(960, 334)),
   dict(box=(397, 401, 960, 36), at=(700, 446), html=bar('amber', 'The triage rules changed after triage', 'Triage again before an agent takes it.', P('Triage again') + MORE)),
   dict(box=(1138, 440, 214, 112), bg=None, hl=False, html='<div class="menu"><div>Add to the pool anyway</div><div>Implement now anyway</div><hr><div class="red">Close task <small>Undo</small></div></div>'),
 ], [(1, 420, 418), (2, 1240, 418), (3, 1290, 245), (4, 1360, 210)],
    [(1, 380, 418), (2, 1122, 470), (3, 1196, 246), (4, 1316, 210), (5, 945, 334)],
    cap_after='After (⋯ shown open)') +
 changes([
  (1, '"Start now" and "Add to pool" links, shown in every state (also here, where triage is out of date).', 'One bar under the title: where the task is, and its one next step in blue (here Triage again).'),
  (2, 'Edit, Triage again, Close task: three equal boxes, Close in red.', 'The other actions valid now are in ⋯; Close task last, red, with Undo.'),
  (3, '"Open in a new tab ↗" text link.', 'Icon ↗ next to ✕ (close the panel).'),
  (4, '"Close" link above the panel (closes the panel) next to "Close task" (closes the task).', 'Gone: ✕ closes the panel.'),
  (5, 'Edit is one of the action boxes.', '✎ next to the title.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the list on the left, the facts, the triage text, models, description, the State row and its pill.</p>' + STATES_LINK)

# ================= PIPELINE TAB =================
PUB, RUN = 'before-pipeline-published.jpg', 'before-pipeline-running.jpg'
seg_running = dict(box=(520, 156, 200, 30), at=(760, 171), html='<span class="seg"><b class="on">All</b><b>Running only</b></span>' + Q('Clear'))
page('page-pipeline.html', 'Pipeline tab (Pipeline page, a task selected)',
 'Two states of the same tab: a task that waits to merge, and a running task. Patches only where a button changes.',
 '<h2>A task that waits to merge into the pool branch</h2>' +
 before_after(PUB, [
   dict(box=(1182, 208, 140, 24), align='r', at=(1170, 219), html=I('↗', 'Open in a new tab')),
   dict(box=(1192, 262, 164, 30), align='r', at=(1150, 277), html=I('✎', 'Edit the task')),
   dict(box=(397, 377, 956, 58), at=(700, 362), html=bar('violet', 'Waiting to merge into the pool branch · nothing to press', 'Gate passed after 1 fix round. The pool merges it; you get a notice in the Inbox if it needs you.', MORE, two=True)),
   seg_running,
 ], [(1, 1230, 277), (2, 1170, 405), (3, 1250, 219), (4, 568, 171)], [(1, 1176, 277), (2, 380, 405), (3, 1166, 220), (4, 505, 171)]) +
 changes([
  (1, '"Edit task" link and "Triage again" box in the panel head.', '✎ only. Triage again is in ⋯.'),
  (2, 'Banner "triaged and ready, not in the pool" with blue Implement now and Add to the pool, while the steps say Waiting to merge.', 'The bar matches the steps: waiting to merge, nothing to press. Rare actions in ⋯.'),
  (3, '"Open in a new tab ↗" text link.', 'Icon ↗ next to ✕.'),
  (4, '"Running only" box that looks like an action; "Clear" blue link.', '"All / Running only" filter switch; Clear quiet.'),
 ]) +
 '<h2>A running task</h2>' +
 before_after(RUN, [
   dict(box=(1182, 208, 140, 24), align='r', at=(1170, 219), html=I('↗', 'Open in a new tab')),
   dict(box=(1192, 262, 164, 30), at=(1150, 277)),
   dict(box=(397, 377, 956, 48), at=(700, 362), html=bar('blue', 'Running: gate, attempt 3 · since 15:02 · nothing to press', '', L('Live log') + DZ('Stop'))),
   seg_running,
 ], [(1, 1230, 277), (2, 900, 400)], [(1, 1176, 277), (2, 380, 400)]) +
 changes([
  (1, '"Edit task" and "Triage again" while the agent works.', 'Nothing: no ✎ and no ⋯ while it runs.'),
  (2, 'Green banner with text only; Stop is far below in the job list, and missing for a pool slot.', 'The bar: running, nothing to press, Live log, and Stop (asks first), for a job and a pool slot.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the list with its pills, the steps and sub-steps, questions, the gate row, result and notes.</p>' + STATES_LINK)

# ================= SYSTEM DIFF =================
DF = 'before-diff.jpg'
page('page-diff.html', 'System diff tab', 'Patches only where a button changes.',
 before_after(DF, [
   dict(box=(1182, 208, 140, 24), align='r', at=(1170, 219), html=I('↗', 'Open in a new tab')),
   dict(box=(1192, 262, 164, 30), align='r', at=(1150, 277), html=I('✎', 'Edit the task')),
   dict(box=(396, 368, 958, 36), at=(380, 386), html='<div style="flex:1;height:100%">' + bar('violet', 'Waiting to merge into the pool branch · nothing to press', '', MORE) + '</div><span class="seg" style="flex:none"><b class="on">Whole branch</b><b>Implement / Fix</b><b>Self-review</b></span>'),
   seg_running,
 ], [(1, 640, 388), (2, 1230, 277)], [(1, 1088, 386), (2, 1176, 277), (3, 380, 386)]) +
 '<p class="cap after">After, when you wrote line comments</p>' +
 shot(DF, [
   dict(box=(1182, 208, 140, 24), align='r', at=(1170, 219), html=I('↗', 'Open in a new tab')),
   dict(box=(1192, 262, 164, 30), align='r', at=(1150, 277), html=I('✎', 'Edit the task')),
   dict(box=(396, 368, 958, 36), at=(380, 386), html='<div style="flex:1;height:100%">' + bar('amber', '2 line comments not sent', 'they go to the agent as one rework round', Q('Discard') + P('Start rework')) + '</div><span class="seg" style="flex:none"><b class="on">Whole branch</b><b>Implement / Fix</b><b>Self-review</b></span>'),
   seg_running,
 ]) +
 changes([
  (1, 'Whole branch, Implement/Fix, Self-review: three boxes that look like actions.', 'One filter switch: it changes which diff you see.'),
  (2, '"Edit task" link and "Triage again" box.', '✎ only; the rest in ⋯.'),
  (3, 'Nothing says what to do with this diff.', 'The same bar as on the other tabs; with line comments written it offers Start rework.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the diff itself, the line "+" buttons, the list on the left.</p>' + STATES_LINK)

# ================= TASKS LIST =================
TL = 'before-tasks.jpg'
undo_rows = [378, 430, 482, 534, 586, 742, 794, 846, 896]
page('page-tasks.html', 'Tasks list', 'Patches only where a button changes. The tree, the pills and the step dots stay exactly as they are.',
 before_after(TL, [
   dict(box=(352, 124, 98, 32), at=(470, 140), html='<span class="seg" style="border-radius:0 6px 6px 0;margin-left:-2px"><b>In the pool <i>35</i></b></span>'),
   dict(box=(1000, 124, 378, 34), align='r', at=(990, 140), html=Q('☑ Select') + Q('View ▾') + O('+ New task')),
   dict(box=(549, 160, 72, 34), at=(640, 177)),
 ] + [dict(box=(1017, y - 10, 22, 20), at=(1050, y), hl=False) for y in undo_rows],
 [(1, 1028, 400), (2, 584, 177), (3, 1190, 140), (4, 400, 140)], [(1, 1028, 404), (2, 584, 177), (3, 985, 140), (4, 400, 166)]) +
 changes([
  (1, 'A small ↻ with no name next to every "Ready" (it triages the row again).', 'Gone from the rows: Triage again is in the task\'s ⋯ and in the Select bar. The pill stays.'),
  (2, '"Flat list" box next to the filters.', 'Moved into the "View" menu.'),
  (3, 'Select, Columns, Group, New task: four boxes, New task blue.', 'Select and View ▾ quiet; "+ New task" outlined (blue only when the list is empty).'),
  (4, '"In the pool 35" looks like a filter tab but is text.', 'A real filter tab.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the tree with groups and sub-groups, the progress bars, the Ready pills, the step dots, the times.</p>' +
 '<p class="keep">Next in detail: the group panel (a group selected) and the Select bar.</p>')

# ================= INBOX =================
IB = 'before-inbox.jpg'
ib_rows = [(219, '8h 3m'), (282, '4h 4m'), (344, '4h 3m')]
page('page-inbox.html', 'Inbox', 'Patches only where a button changes; below, every kind of Inbox item with its one next step.',
 before_after(IB, [
   dict(box=(20, 120, 480, 28), at=(560, 134), html='<span class="seg"><b class="on">Waits for you <i class="r">3</i></b><b>Parked <i>0</i></b><b>Open questions <i>0</i></b><b>Answered by the master <i>199</i></b></span>'),
 ] + [dict(box=(670, y - 10, 166, 20), at=(840, y), html=f'<span class="fa" style="font-size:12px;color:#e05a52">{t.split()[0]}</span>{L("Open Automations")}' + '<span class="bt q i" style="height:20px;width:20px" title="Dismiss">✕</span>') for y, t in ib_rows]
   + [dict(box=(1318, 209 + 37 * k, 40, 20), at=(1362, 219 + 37 * k), hl=(k == 0), html='<span style="color:#a19f9d;font-weight:600">Undo</span>') for k in range(19)],
 [(1, 250, 134), (2, 780, 219), (3, 1337, 237)], [(1, 520, 134), (2, 858, 219), (3, 1390, 219)]) +
 changes([
  (1, 'Four counters you cannot click.', 'A filter switch with the same counts.'),
  (2, 'A "Schedule stopped" item has only the link "Open Automations": you cannot clear it.', 'The link stays; ✕ Dismiss (with Undo) clears it. Opened, the item also offers Run now (below).'),
  (3, '199 blue "Undo" links, the brightest thing on the page.', 'Grey Undo: there when needed.'),
 ]) + INBOX_STATES + POOL_WORDS.replace('<h2 id="words">One word per action</h2>', '<h2>One word per action (Inbox and Pool)</h2>') + OPEN_Q)

# ================= POOL =================
PL = 'before-pool.jpg'
page('page-pool.html', 'Pool', 'Patches only where a button changes; below, the state line in every pool state and the row actions.',
 before_after(PL, [
   dict(box=(252, 128, 914, 28), at=(1170, 142), html='<span class="mu">Nothing to press · about 14 h 40 min left · you get a notice in the Inbox when a task needs you</span>'),
   dict(box=(1174, 124, 204, 36), align='r', at=(1165, 142), html=O('Pause') + MORE),
   dict(box=(1166, 162, 210, 44), bg=None, hl=False, html='<div class="menu"><div class="red">Pause now <small>stops the agents</small></div></div>', style='align-items:flex-start'),
   dict(box=(489, 389, 176, 28), at=(480, 402), html=L('Final PR (draft) ↗')),
 ], [(1, 1280, 142), (2, 580, 402), (3, 160, 142)], [(1, 1160, 142), (2, 474, 403), (3, 252, 118)]) +
 changes([
  (1, '"Pause pool" and "Pause now": two equal boxes; which one is safe?', '"Pause" lets started tasks finish. "Pause now" stops the agents: in ⋯, red, asks first.'),
  (2, '"Open the final PR (draft)…" grey box inside a line of text.', 'A link "Final PR (draft) ↗". When the run is done and the PR must be opened, it is the blue step of the state line.'),
  (3, 'Only the chip says the state; nothing says whether to do anything.', 'One sentence next to the chip: here "nothing to press". The other states below.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the chip, the progress, the tiles, the warnings, Running now, Queue, Events.</p>' +
 POOL_STATES.replace('Pool: the bar in every state', 'Pool: the state line in every state (drawn here as a bar to read it alone)') +
 '<h2>Row actions (not drawn)</h2><ol class="rules"><li><b>Running now:</b> a quiet ⋯ at the end of each row: Open in Pipeline, Live log, <b style="color:var(--red)">Stop this task</b> (asks first; server part merged with #852).</li>'
 '<li><b>Queue:</b> one visible action by status: Interrupted → Put back, Not triaged or stale → Triage, Needs a person → "Answer ↗" (to its Inbox item) <span class="new">NEW</span>; a quiet ⋯: Move to the top <span class="new">NEW</span>, Open in Pipeline, Remove from the pool <span class="new">NEW</span>. Drag and Alt+↑/↓ stay.</li>'
 '<li><b>Empty queue:</b> one "Pick tasks" in the state line; the queue header keeps its "Add tasks" link.</li></ol>')

# ================= AUTOMATIONS =================
AU = 'before-automations.jpg'
page('page-automations.html', 'Automations', 'Patches only where a button changes.',
 before_after(AU, [
   dict(box=(140, 126, 380, 30), at=(530, 141), html='<span class="seg"><b class="on">All <i>5</i></b><b>On <i>5</i></b><b>Off <i>0</i></b><b>Need a look <i class="r">3</i></b></span>'),
 ], [(1, 260, 141)], [(1, 420, 141)]) +
 changes([(1, '"5 on", "0 off", "3 need a look" are chips you cannot click.', 'The same counts as a filter switch: click "Need a look" to see the three.')]) +
 '<p class="keep"><b>Unchanged:</b> "+ New schedule" (already right), the table and its toggles.</p>')

# ================= KNOWLEDGE =================
KN = 'before-knowledge.jpg'
page('page-knowledge.html', 'Knowledge', 'Patches only where a button changes.',
 before_after(KN, [
   dict(box=(1196, 124, 182, 32), align='r', at=(1185, 140), html=Q('Add skill') + O('+ New entry')),
   dict(box=(1288, 266, 66, 32), at=(1270, 300), html=P('Reject')),
 ], [(1, 1320, 140), (2, 1320, 282)], [(1, 1180, 140), (2, 1320, 252)]) +
 changes([
  (1, '"Add skill" box and blue "+ New entry".', 'Add skill quiet, "+ New entry" outlined, like New task and New schedule.'),
  (2, 'Every proposal has the same grey Reject.', 'The open proposal has its one possible step in blue (Accept is not possible: its text says why). Closed ones keep the plain Reject.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the tree, the search, the proposal texts and diffs.</p>')

# ================= DECISIONS =================
DC = 'before-decisions.jpg'
page('page-decisions.html', 'Decisions', 'Patches only where a button changes.',
 before_after(DC, [
   dict(box=(82, 157, 100, 26), at=(200, 170)),
   dict(box=(316, 124, 120, 30), align='r', at=(300, 137), html=O('+ New decision')),
   dict(box=(888, 172, 54, 50), at=(800, 196)),
 ], [(1, 130, 170), (2, 914, 196)], [(1, 300, 139), (2, 914, 196)]) +
 changes([
  (1, '"New decision": a small blue pill glued to "69 records".', '"+ New decision" outlined at the right of the panel title, like the other pages.'),
  (2, 'A big "+" circle in the empty panel that looks like a button and does nothing.', 'Just the text.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the list, the search, the status filter.</p>')

# ================= SETTINGS =================
ST = 'before-settings.jpg'
page('page-settings.html', 'Settings', 'Patches only where a button changes; the second picture is the same form after a change.',
 before_after(ST, [
   dict(box=(252, 209, 102, 42), at=(300, 260)),
   dict(box=(386, 441, 268, 34), at=(700, 458), html=Q('Check') + Q('Detect from the repository')),
 ], [(1, 302, 230), (2, 520, 458)], [(1, 302, 230), (2, 370, 458)]) +
 '<p class="cap after">After, once something changed</p>' +
 shot(ST, [
   dict(box=(252, 209, 102, 42), at=(300, 260)),
   dict(box=(386, 441, 268, 34), at=(700, 458), html=Q('Check') + Q('Detect from the repository')),
   dict(box=(716, 272, 318, 38), bg=None, hl=False, style='border:1px solid #4fa3e3;border-radius:6px;'),
   dict(box=(374, 510, 1002, 46), bg=None, html='<div style="display:flex;align-items:center;gap:10px;width:100%;height:100%;border:1px solid #3b3a39;border-radius:8px;background:#2d2c2b;padding:0 8px 0 14px"><span style="flex:1">1 unsaved change: Base branch</span>' + Q('Discard') + P('Save') + '</div>'),
 ], [(3, 362, 533)]) +
 changes([
  (1, '"Save name" is big and blue before anything changed.', 'No Save until you change something.'),
  (2, '"Check" and "Detect from the repository" look like Save.', 'Quiet helpers.'),
  (3, '—', 'After a change: one bar with what changed, Discard and one blue Save.'),
 ]) + '<p class="keep"><b>Unchanged:</b> the sections list, the fields and their notes.</p>')

# ================= HUB =================
rows = [
 ('page-task.html', 'Task tab', 'One next-step bar instead of the action row; ✎ by the title; ↗ ✕ icons.'),
 ('page-pipeline.html', 'Pipeline tab', 'The banner becomes the same bar; head buttons go; Stop on the bar while it runs.'),
 ('page-diff.html', 'System diff tab', 'The scope buttons become one filter; the bar offers Start rework after line comments.'),
 ('task-pipeline.html', 'Task panel: every state', 'The bar in all 21 states, the ⋯ menu, one word per action. Shared by the three tabs above.'),
 ('page-tasks.html', 'Tasks list', 'No ↻ in the rows; Select and View quiet, + New task outlined; "In the pool" a real filter.'),
 ('page-inbox.html', 'Inbox', 'Counters become filters; Dismiss on every item; grey Undo; every item kind with its step.'),
 ('page-pool.html', 'Pool', 'Pause + ⋯ Pause now; one sentence on what to do; Final PR as a link; every pool state.'),
 ('page-automations.html', 'Automations', 'The on / off / need-a-look chips become a filter.'),
 ('page-knowledge.html', 'Knowledge', 'Add skill quiet, + New entry outlined; the open proposal\'s Reject is the blue step.'),
 ('page-decisions.html', 'Decisions', '+ New decision outlined at the panel title; the fake "+" circle goes.'),
 ('page-settings.html', 'Settings', 'No Save before a change; then one Save bar; Check and Detect quiet.'),
]
lst = '\n'.join(f'<li><a class="a" href="{f}">{t}</a> <span class="mu">— {d}</span></li>' for f, t, d in rows)
page('index.html', 'Button design: every page', 'One file per page. On each: your screenshot on top, and below the same screenshot with patches only where a button changes (dashed outline). Status pills, steps, trees and lists are not changed.',
 '<h2>The rules</h2><ol class="rules">'
 '<li><b>Blue = the next step</b>, one per screen area. <b>Outlined</b> = a real second choice. <b>Quiet</b> (grey, no box) = routine. <b style="color:var(--red)">Red outline</b> = stops or deletes, asks first.</li>'
 '<li><b>A link goes somewhere</b> (blue text, ↗ for a new tab); it never does an action.</li>'
 '<li><b>A filter changes what you see</b>: a segmented switch or a dropdown, never a lone box.</li>'
 '<li><b>A screen with a flow</b> (a task, the pool) says in one sentence where things are and puts the next step next to it; when there is nothing to do it says "nothing to press".</li>'
 '<li><b>Everything else</b> a thing can do is in ⋯, in flow order, Close last in red with Undo.</li>'
 '<li><b>Edit is ✎</b> by the title; ↗ and ✕ are quiet icons in the corner. Forms show Save only after a change.</li>'
 '</ol><h2>Pages</h2><ol class="rules">' + lst + '</ol>')

print('ok')
