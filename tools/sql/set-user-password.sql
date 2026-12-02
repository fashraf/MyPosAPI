-- Set (or reset) a person's password, or change their email/mobile, straight in a client's database.
--
-- Where people are stored:
--   * Client users (POS, back office, mobile app): table core.app_user in THAT client's own database.
--     Find the database name in the control database:  SELECT tenant_id, slug, name, db_name FROM control.tenant;
--   * Ayn (super admin) users: table control.admin_user in the control database (same columns password_hash / password_salt).
--
-- How to run (PostgreSQL, psql or pgAdmin's Query Tool), connected to the client's database:
--   1. Change the three values in the "settings" line below.
--   2. Run the whole file. It prints the row it changed. Takes a few seconds (the password is hashed 210,000 times,
--      the same way the API does, so the API accepts it).
-- Safe to run again. Nothing is deleted. Needs the pgcrypto extension (installed with PostgreSQL; created below).

CREATE EXTENSION IF NOT EXISTS pgcrypto;

DO $$
DECLARE
  -- settings ---------------------------------------------------------------------------------------------------
  v_find      text := 'owner@alnoor.sa';   -- the person's CURRENT email or mobile
  v_password  text := 'Demo@1234';         -- new password (at least 8 characters), or NULL to keep the current one
  v_new_email text := NULL;                -- new email, or NULL to keep it   (must not be used by anyone else on the platform)
  v_new_phone text := NULL;                -- new mobile, or NULL to keep it
  ---------------------------------------------------------------------------------------------------------------
  v_iter  int := 210000;
  v_salt  bytea;
  u       bytea;
  t       bit(256);
  i       int;
  v_id    bigint;
BEGIN
  SELECT user_id INTO v_id FROM core.app_user
   WHERE lower(email) = lower(trim(v_find)) OR phone = trim(v_find)
      OR right(regexp_replace(phone, '\D', '', 'g'), 9) = right(regexp_replace(v_find, '\D', '', 'g'), 9) AND v_find !~ '@'
   LIMIT 1;
  IF v_id IS NULL THEN RAISE EXCEPTION 'No user with email or mobile "%" in this database.', v_find; END IF;

  IF v_password IS NOT NULL THEN
    IF length(v_password) < 8 THEN RAISE EXCEPTION 'Use at least 8 characters.'; END IF;
    -- PBKDF2-HMAC-SHA256, one 32-byte block: exactly what the API's PasswordHasher does.
    v_salt := gen_random_bytes(16);
    u := hmac(v_salt || '\x00000001'::bytea, convert_to(v_password, 'UTF8'), 'sha256');
    t := ('x' || encode(u, 'hex'))::bit(256);
    FOR i IN 2..v_iter LOOP
      u := hmac(u, convert_to(v_password, 'UTF8'), 'sha256');
      t := t # ('x' || encode(u, 'hex'))::bit(256);
    END LOOP;
    UPDATE core.app_user
       SET password_hash = 'pbkdf2$' || v_iter || '$' || encode(decode(lpad(to_hex_bits(t), 64, '0'), 'hex'), 'base64'),
           password_salt = encode(v_salt, 'base64'),
           updated_at_utc = now() AT TIME ZONE 'utc'
     WHERE user_id = v_id;
  END IF;

  IF v_new_email IS NOT NULL THEN UPDATE core.app_user SET email = lower(trim(v_new_email)), updated_at_utc = now() AT TIME ZONE 'utc' WHERE user_id = v_id; END IF;
  IF v_new_phone IS NOT NULL THEN UPDATE core.app_user SET phone = trim(v_new_phone), updated_at_utc = now() AT TIME ZONE 'utc' WHERE user_id = v_id; END IF;

  RAISE NOTICE 'Updated user %.', v_id;
END $$;

SELECT user_id, name_en, email, phone, role_id, status, (password_hash IS NOT NULL) AS has_password, updated_at_utc
  FROM core.app_user ORDER BY user_id;
