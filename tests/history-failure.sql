-- Fail exactly the first cancellation history insert in this disposable test database.
CREATE SEQUENCE test_history_attempt;
CREATE FUNCTION test_history_failure() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.status = 'cancelled' THEN
    IF nextval('test_history_attempt') = 1 THEN
      RAISE EXCEPTION 'test history write failure';
    END IF;
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER fail_first_cancel BEFORE INSERT ON booking_history
FOR EACH ROW EXECUTE FUNCTION test_history_failure();
