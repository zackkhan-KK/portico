-- The rows the e2e profile of tests/E2eProvision writes, as stable text: one line per row, ids, timestamps, TOTP secrets and password salts left out
-- (they are random on every run by design), everything else kept. Read by bin/demo-seed-proof.sh, which dumps the database a baseline build of the
-- provisioner wrote and the one the current build wrote, and requires the two dumps to be identical.
-- Scope: the three tenants the e2e profile and its fixtures own. The demo tenant is not in it, so a demo run beside it cannot change the answer unless it
-- changed an e2e row.
\pset format unaligned
\pset tuples_only on
\pset fieldsep '|'

select 'tenant', slug, name, config::text, branding::text
from tenant where slug in ('lakeforest', 'othercity', 'docscity') order by slug;

select 'form', t.slug, f.key, f.version, f.title, f.is_active, f.schema::text
from form_definition f join tenant t on t.id = f.tenant_id
where t.slug in ('lakeforest', 'othercity', 'docscity') order by t.slug, f.key, f.version;

select 'staff', t.slug, u.email, u.display_name, u.role, u.status, u.mfa_secret is not null, u.mfa_enrolled_at is not null,
       u.failed_logins, u.locked_until is null, u.last_login_at is null,
       split_part(u.password_hash, '$', 2) || '$' || split_part(u.password_hash, '$', 3) || '$' || split_part(u.password_hash, '$', 4), length(u.password_hash)
from staff_user u join tenant t on t.id = u.tenant_id
where t.slug in ('lakeforest', 'othercity', 'docscity') order by t.slug, u.email;

select 'account', t.slug, a.email, a.status, a.email_verified_at is not null, a.failed_logins, a.locked_until is null,
       split_part(a.password_hash, '$', 2) || '$' || split_part(a.password_hash, '$', 3) || '$' || split_part(a.password_hash, '$', 4), length(a.password_hash)
from business_account a join tenant t on t.id = a.tenant_id
where t.slug in ('lakeforest', 'othercity', 'docscity') order by t.slug, a.email;

select 'business', t.slug, b.legal_name, b.source, b.status, coalesce(a.email::text, '-'), coalesce(b.dba, '-'), coalesce(b.business_type, '-'),
       coalesce(b.contact_name, '-'), coalesce(b.contact_email::text, '-'), coalesce(b.contact_phone, '-'), coalesce(b.address_line1, '-'),
       coalesce(b.city, '-'), coalesce(b.state, '-'), coalesce(b.postal_code, '-')
from business b join tenant t on t.id = b.tenant_id left join business_account a on a.id = b.account_id
where t.slug in ('lakeforest', 'othercity', 'docscity') order by t.slug, b.legal_name;

select 'submission', t.slug, coalesce(b.legal_name, '-'), f.key, s.form_version, s.data::text, s.status, coalesce(s.submitter_email::text, '-'),
       s.idempotency_key is null, s.reference is null, s.reviewed_by is null, s.assigned_to is null
from submission s join tenant t on t.id = s.tenant_id join form_definition f on f.id = s.form_definition_id left join business b on b.id = s.business_id
where t.slug in ('lakeforest', 'othercity', 'docscity') order by t.slug, b.legal_name, s.data::text;

select 'counts', t.slug,
       (select count(*) from login_attempt x where x.tenant_id = t.id),
       (select count(*) from audit_event x where x.tenant_id = t.id),
       (select count(*) from submission_note x where x.tenant_id = t.id),
       (select count(*) from claim_token x where x.tenant_id = t.id)
from tenant t where t.slug in ('lakeforest', 'othercity', 'docscity') order by t.slug;
