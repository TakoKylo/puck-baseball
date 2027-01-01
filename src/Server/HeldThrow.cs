#if !CLIENT_BUILD
using UnityEngine;

namespace PuckBaseball
{
    // Throwing with the button. As long as a player holds it the ball stays on their stick, whatever they do with it.
    // When they let go in a swing (StickThrow), that throws the ball. Without one it only comes off the stick.
    internal sealed class HeldThrow
    {
        public enum Ball { OnStick, Thrown, LetGo }

        // Nobody lets go at exactly the fastest moment of a swing. So many seconds after it, or before it, the ball
        // still flies as it would have then. In a slow swing they have until it ends, but no longer than LATEST.
        // One that hasn't begun when they let go has to right away.
        private const float LATE = 0.25f, LATEST = 0.5f, EARLY = 0.25f, BEGINS = 0.1f;
        private const float NEVER = -100f;

        public readonly StickThrow Swing = new StickThrow();
        private bool held;
        private float swungAt = NEVER;     // any swing that throws the ball if they let go
        private float surelyAt = NEVER;    // one that can't be anything else
        private float letGoAt = NEVER;

        // How fast the ball was on the stick after they let go, at the most. That is what it has without a swing.
        public Vector3 Speed { get; private set; }

        public bool HasSwung => surelyAt != NEVER;
        public bool JustSwung => surelyAt == Time.time;

        // They have swung and not let go, and now it is too late for that.
        public bool IsWasted => HasSwung && !IsInTime(surelyAt);

        private bool IsInTime(float swing) => Time.time - swing <= (Swing.MovesOn ? LATEST : LATE);

        public void Reset()
        {
            Swing.Reset();
            held = false;
            letGoAt = NEVER;
            ForgetSwings();
        }

        // Only swings count that they make from now on. That the stick is pulled back already still does.
        public void ForgetSwings() => swungAt = surelyAt = NEVER;

        // For every physics step in which the ball is on the stick. Says only once that they have let go of it.
        public Ball Step(Grip grip, Player thrower, Vector3 ball, Quaternion forward)
        {
            if (Swing.Step(thrower, ball, forward))
            {
                swungAt = Time.time;
                if (Swing.IsSure) surelyAt = Time.time;
            }
            if (grip == Grip.Held)
            {
                held = true;
                letGoAt = NEVER;
                return Ball.OnStick;
            }
            if (!held) return Ball.OnStick;

            if (letGoAt == NEVER)
            {
                letGoAt = Time.time;
                Speed = Vector3.zero;
            }
            Vector3 speed = thrower.Stick.Rigidbody.GetPointVelocity(ball);
            if (speed.sqrMagnitude > Speed.sqrMagnitude) Speed = speed;

            Ball now = Ball.LetGo;
            if (grip == Grip.Dropped) Speed = Vector3.zero;
            else if (IsInTime(swungAt)) now = Ball.Thrown;
            else if (Time.time - letGoAt < (Swing.IsUnderWay ? EARLY : BEGINS)) return Ball.OnStick;
            held = false;
            letGoAt = NEVER;
            ForgetSwings();
            return now;
        }
    }
}
#endif
