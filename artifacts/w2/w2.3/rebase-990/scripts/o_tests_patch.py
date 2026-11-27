p = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/db/tests/submit_v2_011_test.sql'
s = open(p).read()
marker = "\n-- Cleanup.\ndelete from tenant where slug like 's011-%';"
assert s.count(marker) == 1
new = """
-- ===========================================================================
-- [O] Round 3 amendment (docs/reviews/W2.2-round3.md item 1): the scanner-only functions refuse what only a bug or a hostile caller would send.
-- ===========================================================================
:to_priv
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
:to_scanner
select s011_text(s011_run(format('select 1 from list_unconsumed_upload_keys(%L::uuid, interval ''0'')', :'ta')), 'ok',
  '[O1] (control) the sweep list with an interval of zero is allowed');
select s011_like(s011_run(format('select 1 from list_unconsumed_upload_keys(%L::uuid, interval ''-1 hour'')', :'ta')), 'err=22023: invalid_interval%',
  '[O1] a NEGATIVE interval is refused by the list (it would list rows that have not expired)');
select s011_like(s011_run(format('select 1 from delete_unconsumed_upload_keys(%L::uuid, array[''x''], interval ''-1 hour'')', :'ta')), 'err=22023: invalid_interval%',
  '[O2] a NEGATIVE interval is refused by the sweep delete (it would remove rows that have not expired)');
select s011_text(s011_run(format('select 1 from delete_unconsumed_upload_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1000) g), interval ''0'')', :'ta')), 'ok',
  '[O3] (control) a list of exactly 1000 keys is accepted by the sweep delete');
select s011_like(s011_run(format('select 1 from delete_unconsumed_upload_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1001) g), interval ''0'')', :'ta')), 'err=22023: too_many_keys%',
  '[O3] 1001 keys are refused by the sweep delete');
select s011_like(s011_run(format('select 1 from known_storage_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1001) g))', :'ta')), 'err=22023: too_many_keys%',
  '[O4] 1001 keys are refused by known_storage_keys');
select s011_text(s011_run(format('select 1 from known_storage_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1000) g))', :'ta')), 'ok',
  '[O4] (control) exactly 1000 are accepted');
:to_app
select s011_like(s011_run(format('select 1 from delete_own_unconsumed_upload_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 21) g))', :'ta')), 'err=22023: too_many_keys%',
  '[O5] the request path''s own delete takes at most 20 keys (a submission names at most 20 files)');
:to_priv
"""
open(p, 'w').write(s.replace(marker, new + marker, 1))
print('ok')
