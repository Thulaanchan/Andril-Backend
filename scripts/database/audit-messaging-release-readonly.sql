-- Read-only release inventory. Run only after confirming the intended hosted
-- endpoint and a TLS verify-full client connection. No DDL or data mutation.
BEGIN READ ONLY;
SELECT current_database() AS database_name, current_user AS auditor,
       inet_server_addr() AS server_address, inet_server_port() AS server_port,
       ssl.ssl AS server_session_tls, ssl.version AS server_session_tls_version
FROM pg_stat_ssl ssl WHERE ssl.pid = pg_backend_pid();

SELECT rolname, rolsuper, rolbypassrls, rolcreatedb, rolcreaterole,
       rolreplication, rolinherit
FROM pg_roles
WHERE rolname IN ('andril_accounts_migrator','andril_accounts_runtime',
                  'andril_chat_runtime','andril_chat_grant_issuer')
ORDER BY rolname;

SELECT n.nspname, n.nspowner::regrole AS owner, n.nspacl
FROM pg_namespace n WHERE left(n.nspname, 7) = 'andril_'
ORDER BY n.nspname;

SELECT c.relname, c.relkind, c.relowner::regrole AS owner,
       c.relrowsecurity, c.relforcerowsecurity, c.relacl
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE left(n.nspname, 7) = 'andril_' AND c.relkind IN ('r','p','v','m','S')
ORDER BY n.nspname, c.relname;

SELECT n.nspname AS schema_name, c.relname AS table_name,
       p.polname AS policy_name, p.polpermissive AS permissive,
       p.polcmd AS command,
       ARRAY(SELECT COALESCE(r.rolname,'PUBLIC')
             FROM unnest(p.polroles) AS policy_role(role_oid)
             LEFT JOIN pg_roles r ON r.oid = policy_role.role_oid) AS policy_roles,
       pg_get_expr(p.polqual,c.oid) AS using_expression,
       pg_get_expr(p.polwithcheck,c.oid) AS check_expression
FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE left(n.nspname, 7) = 'andril_'
ORDER BY n.nspname,c.relname,p.polname;

SELECT p.oid::regprocedure AS function_signature,
       p.proowner::regrole AS owner, p.prosecdef AS security_definer,
       p.proacl, p.proconfig
FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
WHERE n.nspname = 'andril_chat'
ORDER BY p.oid::regprocedure::text;

SELECT d.defaclrole::regrole AS object_creator,
       COALESCE(n.nspname,'<global>') AS schema_name,
       d.defaclobjtype AS object_type, d.defaclacl
FROM pg_default_acl d LEFT JOIN pg_namespace n ON n.oid = d.defaclnamespace
WHERE left(n.nspname, 7) = 'andril_' OR d.defaclnamespace = 0
ORDER BY 1,2,3;

SELECT member.rolname AS member_role, granted.rolname AS granted_role,
       m.admin_option, m.inherit_option, m.set_option
FROM pg_auth_members m
JOIN pg_roles member ON member.oid = m.member
JOIN pg_roles granted ON granted.oid = m.roleid
WHERE member.rolname IN ('andril_accounts_migrator','andril_accounts_runtime',
                         'andril_chat_runtime','andril_chat_grant_issuer')
   OR granted.rolname IN ('andril_accounts_migrator','andril_accounts_runtime',
                          'andril_chat_runtime','andril_chat_grant_issuer')
ORDER BY 1,2;

-- Effective inherited membership can include indirect chains.
SELECT member.rolname AS messaging_role, granted.rolname AS inherited_role
FROM pg_roles member CROSS JOIN pg_roles granted
WHERE member.rolname IN ('andril_accounts_migrator','andril_accounts_runtime',
                         'andril_chat_runtime','andril_chat_grant_issuer')
  AND member.oid <> granted.oid
  AND pg_has_role(member.oid, granted.oid, 'USAGE')
ORDER BY 1,2;

SELECT requested.role_name, roles.oid IS NOT NULL AS role_exists,
       objects.schema_oid IS NOT NULL AS chat_schema_exists,
       objects.message_oid IS NOT NULL AS messages_table_exists,
       objects.grant_oid IS NOT NULL AS operation_grants_table_exists,
       objects.issuer_oid IS NOT NULL AS issuer_function_exists,
       CASE WHEN roles.oid IS NOT NULL AND objects.schema_oid IS NOT NULL THEN
           has_schema_privilege(roles.oid,objects.schema_oid,'USAGE') END AS schema_usage,
       CASE WHEN roles.oid IS NOT NULL AND objects.message_oid IS NOT NULL THEN
           has_table_privilege(roles.oid,objects.message_oid,'SELECT') END AS direct_message_read,
       CASE WHEN roles.oid IS NOT NULL AND objects.grant_oid IS NOT NULL THEN
           has_table_privilege(roles.oid,objects.grant_oid,'INSERT') END AS direct_grant_insert,
       CASE WHEN roles.oid IS NOT NULL AND objects.issuer_oid IS NOT NULL THEN
           has_function_privilege(roles.oid,objects.issuer_oid,'EXECUTE') END AS may_issue_grant
FROM (VALUES ('andril_accounts_runtime'),('andril_chat_runtime'),
             ('andril_chat_grant_issuer')) AS requested(role_name)
LEFT JOIN pg_roles AS roles ON roles.rolname = requested.role_name
CROSS JOIN LATERAL (
    SELECT to_regnamespace('andril_chat') AS schema_oid,
           to_regclass('andril_chat.messages') AS message_oid,
           to_regclass('andril_chat.operation_grants') AS grant_oid,
           to_regprocedure('andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)') AS issuer_oid
) AS objects;

-- Full effective function and direct table privilege matrices for exact roles.
SELECT r.rolname AS messaging_role, p.oid::regprocedure AS function_signature,
       has_function_privilege(r.oid,p.oid,'EXECUTE') AS effective_execute
FROM pg_roles r CROSS JOIN pg_proc p
JOIN pg_namespace n ON n.oid = p.pronamespace
WHERE r.rolname IN ('andril_accounts_runtime','andril_chat_runtime','andril_chat_grant_issuer')
  AND n.nspname = 'andril_chat'
ORDER BY 1,2;

SELECT r.rolname AS messaging_role, c.relname AS chat_table,
       has_table_privilege(r.oid,c.oid,'SELECT') AS direct_select,
       has_table_privilege(r.oid,c.oid,'INSERT') AS direct_insert,
       has_table_privilege(r.oid,c.oid,'UPDATE') AS direct_update,
       has_table_privilege(r.oid,c.oid,'DELETE') AS direct_delete
FROM pg_roles r CROSS JOIN pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE r.rolname IN ('andril_accounts_runtime','andril_chat_runtime','andril_chat_grant_issuer')
  AND n.nspname = 'andril_chat' AND c.relkind IN ('r','p')
ORDER BY 1,2;
ROLLBACK;
