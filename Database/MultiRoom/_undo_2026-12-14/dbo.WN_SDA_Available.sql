
CREATE   FUNCTION dbo.WN_SDA_Available (@BookingId INT)
RETURNS DECIMAL(18,2)
AS
BEGIN
    RETURN dbo.WN_SDA_Received(@BookingId)
         + ISNULL((SELECT SUM(m.Amount) FROM dbo.WN_SecurityDepositMovements m WITH (NOLOCK)
                    WHERE m.BookingId = @BookingId AND m.MovementType = 'Adjustment'), 0);
END
