DO $$
BEGIN
  IF (SELECT count(*) FROM schema_versions) <> 4 OR NOT EXISTS
     (SELECT FROM schema_versions WHERE version LIKE '%.Migrations.004\_proposals.sql') OR NOT EXISTS
     (SELECT FROM schema_versions WHERE version LIKE '%.Migrations.003\_creation\_request.sql') OR NOT EXISTS
     (SELECT FROM schema_versions WHERE version LIKE '%.Migrations.001\_bookings.sql') OR NOT EXISTS
     (SELECT FROM schema_versions WHERE version LIKE '%.Migrations.002\_notification\_outbox.sql') THEN
    RAISE EXCEPTION 'Expected four migrations exactly once';
  END IF;
  IF EXISTS (SELECT FROM bookings WHERE creation_request_id IS NULL) THEN
    RAISE EXCEPTION 'Missing creation request ID';
  END IF;
  IF (SELECT array_agg(event ORDER BY event) FROM notification_outbox)
       IS DISTINCT FROM ARRAY['cancelled','confirmed'] THEN
    RAISE EXCEPTION 'Expected one notification per committed event after rollback and replays';
  END IF;
  IF (SELECT count(*) FROM bookings) <> 1 OR (SELECT count(*) FROM creation_keys) <> 1 THEN
    RAISE EXCEPTION 'Duplicate booking or key after replay';
  END IF;
  IF (SELECT array_agg(status ORDER BY seq) FROM booking_history)
       IS DISTINCT FROM ARRAY['requested','confirmed','cancelled'] THEN
    RAISE EXCEPTION 'Expected exactly one history entry per transition';
  END IF;
END $$;
