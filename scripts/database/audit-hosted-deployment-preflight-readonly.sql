-- Read-only: report every deployment-identity predicate (no fail-fast). Tab-separated for tooling.
\set ON_ERROR_STOP on
\pset format unaligned
\pset tuples_only on
\pset fieldsep '	'

SELECT 'meta' AS section, 'database' AS check_id, 'postgres' AS expected, current_database() AS actual,
       (current_database() = 'postgres')::text AS match, '' AS correction, 'Target database' AS justification;

SELECT 'role_attr' AS section, r.rolname AS check_id,
       'no_super_bypass_createrole_createdb_replication' AS expected,
       concat_ws(',', CASE WHEN r.rolsuper THEN 'super' END, CASE WHEN r.rolbypassrls THEN 'bypassrls' END,
         CASE WHEN r.rolcreaterole THEN 'createrole' END, CASE WHEN r.rolcreatedb THEN 'createdb' END,
         CASE WHEN r.rolreplication THEN 'replication' END) AS actual,
       (NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication)::text AS match,
       '' AS correction, 'Restricted deployment roles' AS justification
FROM pg_roles r
WHERE r.rolname IN ('andril_accounts_migrator','andril_application_owner','andril_deployment_migrator')
ORDER BY r.rolname;

SELECT 'role_attr' AS section, r.rolname || '.rolinherit' AS check_id,
       CASE WHEN r.rolname IN ('andril_application_owner','andril_deployment_migrator') THEN 'false' ELSE 'any' END AS expected,
       r.rolinherit::text AS actual,
       CASE WHEN r.rolname IN ('andril_application_owner','andril_deployment_migrator') THEN (NOT r.rolinherit)::text ELSE 'n/a' END AS match,
       '' AS correction, 'NOINHERIT owner login roles' AS justification
FROM pg_roles r
WHERE r.rolname IN ('andril_accounts_migrator','andril_application_owner','andril_deployment_migrator');

SELECT 'schema_owner' AS section, n.nspname AS check_id,
       CASE WHEN n.nspname = 'andril_identity' THEN 'andril_accounts_migrator' ELSE 'andril_application_owner' END AS expected,
       pg_get_userbyid(n.nspowner) AS actual,
       (pg_get_userbyid(n.nspowner) = CASE WHEN n.nspname = 'andril_identity' THEN 'andril_accounts_migrator' ELSE 'andril_application_owner' END)::text AS match,
       '' AS correction, '20-track schema ownership' AS justification
FROM pg_namespace n
WHERE n.nspname LIKE 'andril\_%' ESCAPE '\'
ORDER BY n.nspname;

SELECT 'membership' AS section, check_id, expected, actual, match, correction, justification FROM (
  SELECT 'deployment_migrator->accounts_migrator.SET' AS check_id, 'true' AS expected,
         pg_has_role('andril_deployment_migrator','andril_accounts_migrator','SET')::text AS actual,
         pg_has_role('andril_deployment_migrator','andril_accounts_migrator','SET')::text AS match,
         'GRANT andril_accounts_migrator TO andril_deployment_migrator WITH SET TRUE' AS correction,
         'OpenTrackConnectionAsync track 1' AS justification
  UNION ALL
  SELECT 'deployment_migrator->application_owner.SET', 'true',
         pg_has_role('andril_deployment_migrator','andril_application_owner','SET')::text,
         pg_has_role('andril_deployment_migrator','andril_application_owner','SET')::text,
         'GRANT andril_application_owner TO andril_deployment_migrator WITH SET TRUE',
         'OpenTrackConnectionAsync tracks 2-20'
  UNION ALL
  SELECT 'application_owner->accounts_migrator.MEMBER', 'true',
         pg_has_role('andril_application_owner','andril_accounts_migrator','MEMBER')::text,
         pg_has_role('andril_application_owner','andril_accounts_migrator','MEMBER')::text,
         'GRANT andril_accounts_migrator TO andril_application_owner WITH INHERIT TRUE',
         'FinancialAuthority cross-schema'
) s;

SELECT 'membership_options' AS section, u.rolname || '->' || r.rolname || '.admin' AS check_id,
       'false' AS expected, coalesce(a.admin_option::text, 'missing') AS actual,
       CASE WHEN a.member IS NULL THEN 'false'
            WHEN NOT a.admin_option THEN 'true' ELSE 'false' END AS match,
       'reconcile-hosted-deployment-identity.psql' AS correction,
       'Exact GRANT options' AS justification
FROM (VALUES ('andril_deployment_migrator','andril_accounts_migrator'),
             ('andril_deployment_migrator','andril_application_owner'),
             ('andril_application_owner','andril_accounts_migrator')) v(member_name, role_name)
JOIN pg_roles u ON u.rolname = v.member_name
JOIN pg_roles r ON r.rolname = v.role_name
LEFT JOIN pg_auth_members a ON a.member = u.oid AND a.roleid = r.oid;

SELECT 'membership_options' AS section, u.rolname || '->' || r.rolname || '.inherit' AS check_id,
       CASE WHEN u.rolname = 'andril_application_owner' THEN 'true' ELSE 'false' END AS expected,
       coalesce(a.inherit_option::text, 'missing') AS actual,
       CASE WHEN a.member IS NULL THEN 'false'
            WHEN u.rolname = 'andril_application_owner' AND a.inherit_option THEN 'true'
            WHEN u.rolname = 'andril_deployment_migrator' AND NOT a.inherit_option THEN 'true'
            ELSE 'false' END AS match,
       'reconcile-hosted-deployment-identity.psql' AS correction,
       'Exact GRANT options' AS justification
FROM (VALUES ('andril_deployment_migrator','andril_accounts_migrator'),
             ('andril_deployment_migrator','andril_application_owner'),
             ('andril_application_owner','andril_accounts_migrator')) v(member_name, role_name)
JOIN pg_roles u ON u.rolname = v.member_name
JOIN pg_roles r ON r.rolname = v.role_name
LEFT JOIN pg_auth_members a ON a.member = u.oid AND a.roleid = r.oid;

SELECT 'membership_options' AS section, u.rolname || '->' || r.rolname || '.set' AS check_id,
       CASE WHEN u.rolname = 'andril_deployment_migrator' THEN 'true' ELSE 'false' END AS expected,
       coalesce(a.set_option::text, 'missing') AS actual,
       CASE WHEN a.member IS NULL THEN 'false'
            WHEN u.rolname = 'andril_deployment_migrator' AND a.set_option THEN 'true'
            WHEN u.rolname = 'andril_application_owner' AND NOT a.set_option THEN 'true'
            ELSE 'false' END AS match,
       'reconcile-hosted-deployment-identity.psql' AS correction,
       'Exact GRANT options' AS justification
FROM (VALUES ('andril_deployment_migrator','andril_accounts_migrator'),
             ('andril_deployment_migrator','andril_application_owner'),
             ('andril_application_owner','andril_accounts_migrator')) v(member_name, role_name)
JOIN pg_roles u ON u.rolname = v.member_name
JOIN pg_roles r ON r.rolname = v.role_name
LEFT JOIN pg_auth_members a ON a.member = u.oid AND a.roleid = r.oid;

SELECT 'db_priv' AS section, rolname || '.CONNECT' AS check_id,
       CASE rolname WHEN 'andril_deployment_migrator' THEN 'true' ELSE 'n/a' END AS expected,
       has_database_privilege(rolname, current_database(), 'CONNECT')::text AS actual,
       CASE WHEN rolname = 'andril_deployment_migrator'
            THEN has_database_privilege(rolname, current_database(), 'CONNECT')::text ELSE 'n/a' END AS match,
       'GRANT CONNECT ON DATABASE' AS correction, 'Migrator login' AS justification
FROM pg_roles
WHERE rolname IN ('andril_deployment_migrator','andril_accounts_migrator','andril_application_owner');

SELECT 'db_priv' AS section, rolname || '.CREATE' AS check_id, 'true' AS expected,
       has_database_privilege(rolname, current_database(), 'CREATE')::text AS actual,
       has_database_privilege(rolname, current_database(), 'CREATE')::text AS match,
       'GRANT CREATE ON DATABASE' AS correction, 'EF bootstrap during deploy window' AS justification
FROM pg_roles
WHERE rolname IN ('andril_accounts_migrator','andril_application_owner');

SELECT 'canonical_entitlements' AS section, 'premium_entitlements_objects' AS check_id,
       'true' AS expected,
       (to_regclass('andril_economy.premium_entitlements') IS NOT NULL
        AND to_regclass('andril_economy.premium_entitlement_transitions') IS NOT NULL)::text AS actual,
       (to_regclass('andril_economy.premium_entitlements') IS NOT NULL
        AND to_regclass('andril_economy.premium_entitlement_transitions') IS NOT NULL)::text AS match,
       '' AS correction, 'Groups track prerequisite' AS justification;

-- 20-track history inventory (matches Backup-AndrilDev.ps1 and DatabaseDeploymentPlan)
SELECT 'migration_history' AS section, track_name AS check_id,
       'see_backup_sidecar' AS expected, row_count::text AS actual, 'compare_sidecar' AS match,
       '' AS correction, 'Per-track EF history row count' AS justification
FROM (
  SELECT 'Accounts' AS track_name, count(*)::bigint AS row_count FROM andril_identity."__EFMigrationsHistory"
  UNION ALL SELECT 'Economy', count(*) FROM andril_economy."__EFMigrationsHistory_Economy"
  UNION ALL SELECT 'FinancialAuthority', count(*) FROM andril_security_authority."__EFMigrationsHistory_Authority"
  UNION ALL SELECT 'Social', count(*) FROM andril_social."__EFMigrationsHistory_Social"
  UNION ALL SELECT 'SocialRuntime', count(*) FROM andril_social."__EFMigrationsHistory_SocialRuntime"
  UNION ALL SELECT 'Groups', count(*) FROM andril_groups."__EFMigrationsHistory_Groups"
  UNION ALL SELECT 'Learning', count(*) FROM andril_learning."__EFMigrationsHistory_Learning"
  UNION ALL SELECT 'LearningCatalogue', count(*) FROM andril_learning."__EFMigrationsHistory_LearningCatalogue"
  UNION ALL SELECT 'LearningCircles', count(*) FROM andril_learning."__EFMigrationsHistory_LearningCircles"
  UNION ALL SELECT 'LearningPeerActivities', count(*) FROM andril_learning."__EFMigrationsHistory_LearningPeers"
  UNION ALL SELECT 'LearningPrivateActivities', count(*) FROM andril_learning."__EFMigrationsHistory_LearningPrivateActivities"
  UNION ALL SELECT 'LearningPublications', count(*) FROM andril_learning."__EFMigrationsHistory_LearningPublications"
  UNION ALL SELECT 'LearningXpRead', count(*) FROM andril_learning."__EFMigrationsHistory_LearningXpRead"
  UNION ALL SELECT 'LearningAi', count(*) FROM andril_ai."__EFMigrationsHistory_AI"
  UNION ALL SELECT 'Diary', count(*) FROM andril_diary."__EFMigrationsHistory_Diary"
  UNION ALL SELECT 'HobbiesGallery', count(*) FROM andril_hobbies."__EFMigrationsHistory_Gallery"
  UNION ALL SELECT 'HobbiesMap', count(*) FROM andril_hobbies."__EFMigrationsHistory_Map"
  UNION ALL SELECT 'HobbiesCommunity', count(*) FROM andril_hobbies."__EFMigrationsHistory_HobbiesCommunity"
  UNION ALL SELECT 'MessagingStore', count(*) FROM andril_chat."__EFMigrationsHistory_Messaging"
  UNION ALL SELECT 'Notifications', count(*) FROM andril_notifications."__EFMigrationsHistory_Notifications"
) t
ORDER BY track_name;

SELECT 'migration_history' AS section, 'total_migration_id_rows_20_tracks' AS check_id,
       '100' AS expected,
       (SELECT sum(row_count)::text FROM (
         SELECT count(*)::bigint AS row_count FROM andril_identity."__EFMigrationsHistory"
         UNION ALL SELECT count(*) FROM andril_economy."__EFMigrationsHistory_Economy"
         UNION ALL SELECT count(*) FROM andril_security_authority."__EFMigrationsHistory_Authority"
         UNION ALL SELECT count(*) FROM andril_social."__EFMigrationsHistory_Social"
         UNION ALL SELECT count(*) FROM andril_social."__EFMigrationsHistory_SocialRuntime"
         UNION ALL SELECT count(*) FROM andril_groups."__EFMigrationsHistory_Groups"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_Learning"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningCatalogue"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningCircles"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningPeers"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningPrivateActivities"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningPublications"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningXpRead"
         UNION ALL SELECT count(*) FROM andril_ai."__EFMigrationsHistory_AI"
         UNION ALL SELECT count(*) FROM andril_diary."__EFMigrationsHistory_Diary"
         UNION ALL SELECT count(*) FROM andril_hobbies."__EFMigrationsHistory_Gallery"
         UNION ALL SELECT count(*) FROM andril_hobbies."__EFMigrationsHistory_Map"
         UNION ALL SELECT count(*) FROM andril_hobbies."__EFMigrationsHistory_HobbiesCommunity"
         UNION ALL SELECT count(*) FROM andril_chat."__EFMigrationsHistory_Messaging"
         UNION ALL SELECT count(*) FROM andril_notifications."__EFMigrationsHistory_Notifications"
       ) all_tracks) AS actual,
       ((SELECT sum(row_count) FROM (
         SELECT count(*)::bigint AS row_count FROM andril_identity."__EFMigrationsHistory"
         UNION ALL SELECT count(*) FROM andril_economy."__EFMigrationsHistory_Economy"
         UNION ALL SELECT count(*) FROM andril_security_authority."__EFMigrationsHistory_Authority"
         UNION ALL SELECT count(*) FROM andril_social."__EFMigrationsHistory_Social"
         UNION ALL SELECT count(*) FROM andril_social."__EFMigrationsHistory_SocialRuntime"
         UNION ALL SELECT count(*) FROM andril_groups."__EFMigrationsHistory_Groups"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_Learning"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningCatalogue"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningCircles"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningPeers"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningPrivateActivities"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningPublications"
         UNION ALL SELECT count(*) FROM andril_learning."__EFMigrationsHistory_LearningXpRead"
         UNION ALL SELECT count(*) FROM andril_ai."__EFMigrationsHistory_AI"
         UNION ALL SELECT count(*) FROM andril_diary."__EFMigrationsHistory_Diary"
         UNION ALL SELECT count(*) FROM andril_hobbies."__EFMigrationsHistory_Gallery"
         UNION ALL SELECT count(*) FROM andril_hobbies."__EFMigrationsHistory_Map"
         UNION ALL SELECT count(*) FROM andril_hobbies."__EFMigrationsHistory_HobbiesCommunity"
         UNION ALL SELECT count(*) FROM andril_chat."__EFMigrationsHistory_Messaging"
         UNION ALL SELECT count(*) FROM andril_notifications."__EFMigrationsHistory_Notifications"
       ) all_tracks) = 100)::text AS match,
       '' AS correction,
       'Sum of MigrationId rows across all 20 __EFMigrationsHistory* tables (not backup sidecar line count 120)' AS justification;