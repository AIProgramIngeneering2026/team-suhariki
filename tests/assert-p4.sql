DO $$
BEGIN
  IF (SELECT count(*) FROM schema_versions) <> 1 OR NOT EXISTS
     (SELECT FROM schema_versions WHERE version LIKE '%.Migrations.001\_bookings.sql') THEN
    RAISE EXCEPTION 'Expected exactly one applied migration';
  END IF;
  IF (SELECT count(*) FROM bookings) <> 1 OR (SELECT count(*) FROM creation_keys) <> 1 THEN
    RAISE EXCEPTION 'Duplicate booking or key after replay';
  END IF;
  IF (SELECT array_agg(status ORDER BY seq) FROM booking_history)
       IS DISTINCT FROM ARRAY['requested','confirmed','cancelled'] THEN
    RAISE EXCEPTION 'Expected exactly one history entry per transition';
  END IF;
END $$;
