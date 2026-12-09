-- Exact, data-free recovery comparison for ANDRIL security objects and role boundaries.
WITH entries AS (
    SELECT 'schema' AS kind, n.nspname AS key,
           jsonb_build_array(pg_get_userbyid(n.nspowner),
               (SELECT jsonb_agg(jsonb_build_array(pg_get_userbyid(a.grantor),pg_get_userbyid(a.grantee),a.privilege_type,a.is_grantable)
                                 ORDER BY a.grantor,a.grantee,a.privilege_type,a.is_grantable)
                  FROM aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) a))::text AS value
      FROM pg_namespace n WHERE n.nspname LIKE 'andril\_%' ESCAPE '\'
    UNION ALL
    SELECT 'relation', n.nspname || '.' || c.relname,
           jsonb_build_array(c.relkind, pg_get_userbyid(c.relowner),
                             (SELECT jsonb_agg(jsonb_build_array(pg_get_userbyid(a.grantor),pg_get_userbyid(a.grantee),a.privilege_type,a.is_grantable)
                                               ORDER BY a.grantor,a.grantee,a.privilege_type,a.is_grantable)
                                FROM aclexplode(coalesce(c.relacl,acldefault((CASE WHEN c.relkind='S' THEN 'S' ELSE 'r' END)::"char",c.relowner))) a),
                             c.relrowsecurity, c.relforcerowsecurity)::text
      FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
     WHERE n.nspname LIKE 'andril\_%' ESCAPE '\'
    UNION ALL
    SELECT 'policy', n.nspname || '.' || c.relname || '.' || p.polname,
           jsonb_build_array(p.polcmd,p.polpermissive,p.polroles,
                             pg_get_expr(p.polqual,p.polrelid),pg_get_expr(p.polwithcheck,p.polrelid))::text
      FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid
      JOIN pg_namespace n ON n.oid=c.relnamespace
     WHERE n.nspname LIKE 'andril\_%' ESCAPE '\'
    UNION ALL
    SELECT 'function', n.nspname || '.' || p.oid::regprocedure::text,
           jsonb_build_array(pg_get_userbyid(p.proowner),
                             (SELECT jsonb_agg(jsonb_build_array(pg_get_userbyid(a.grantor),pg_get_userbyid(a.grantee),a.privilege_type,a.is_grantable)
                                               ORDER BY a.grantor,a.grantee,a.privilege_type,a.is_grantable)
                                FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a),
                             p.prosecdef,p.proconfig,
                             md5(pg_get_functiondef(p.oid)))::text
      FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
     WHERE n.nspname LIKE 'andril\_%' ESCAPE '\'
    UNION ALL
    SELECT 'default_acl', pg_get_userbyid(d.defaclrole) || ':' || coalesce(n.nspname,'') || ':' || d.defaclobjtype::text,
           d.defaclacl::text
      FROM pg_default_acl d LEFT JOIN pg_namespace n ON n.oid=d.defaclnamespace
     WHERE (n.nspname LIKE 'andril\_%' ESCAPE '\' OR pg_get_userbyid(d.defaclrole) LIKE 'andril\_%' ESCAPE '\')
    UNION ALL
    SELECT 'role', r.rolname,
           jsonb_build_array(r.rolcanlogin,r.rolsuper,r.rolcreatedb,r.rolcreaterole,
                             r.rolreplication,r.rolbypassrls,r.rolinherit)::text
      FROM pg_roles r WHERE r.rolname LIKE 'andril\_%' ESCAPE '\'
    UNION ALL
    SELECT 'membership', role.rolname || '>' || member.rolname,
           jsonb_build_array(m.admin_option,m.inherit_option,m.set_option)::text
      FROM pg_auth_members m JOIN pg_roles role ON role.oid=m.roleid
      JOIN pg_roles member ON member.oid=m.member
     WHERE role.rolname LIKE 'andril\_%' ESCAPE '\'
        OR member.rolname LIKE 'andril\_%' ESCAPE '\'
)
SELECT kind || E'\t' || key || E'\t' || value FROM entries ORDER BY kind,key,value;
