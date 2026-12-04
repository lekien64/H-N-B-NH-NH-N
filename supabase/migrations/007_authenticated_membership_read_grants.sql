-- So Hen CT - Explicit read grants for authenticated organization discovery.
-- RLS remains enabled and continues to restrict rows to the signed-in user's memberships.
-- This migration does not grant direct write access to organization or membership tables.

grant usage on schema public to authenticated;

grant select on table public.organization_members to authenticated;
grant select on table public.organizations to authenticated;

revoke all on table public.organization_members from anon;
revoke all on table public.organizations from anon;

-- Keep membership and organization data protected by the existing RLS policies:
-- "members read own membership" and "members read own organizations".
