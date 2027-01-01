#if !CLIENT_BUILD
using System.Collections.Generic;
using UnityEngine;

namespace PuckBaseball
{
    // Throwing with the stick. While somebody has the ball on theirs, this follows how they move it and says
    // when they have swung it, and how: right after the fastest moment. Only a quick swing forward is one. They can
    // pull the stick back as fast as they like, or move it slowly. Whether the ball leaves is up to HeldThrow.
    internal sealed class StickThrow
    {
        private const float SLOWEST = 8f;     // m/s forward, at the fastest
        private const float SHORTEST = 0.5f;  // metres forward
        // From the side where they don't hold the stick it comes forward more slowly. So fast is enough there if they
        // let go of the ball in it.
        private const float SLOWEST_BACKHAND = 5.5f;
        // A stick that was pulled back fast swings forward again by itself, up to 11 m/s. So the player has to
        // aim it somewhere else, too: degrees since that many seconds before the stick began to move.
        private const float AIM_MOVES = 20f, AIM_LEADS = 0.06f;
        // After a throw the stick is on the side where they don't hold it, and on the way back from there it comes
        // forward first. From that side it is only sure to be a throw if they have pulled the ball back there: metres
        // to the side of the shoulder, and metres back.
        private const float FAR_SIDE = 0.7f, PULLED_BACK = 0.8f;
        // Of the top speed. A mouse doesn't move evenly, so one slower step isn't the end of the swing, and one
        // single step doesn't say where it went: in a fast swing the stick turns by 8 degrees from step to step.
        private const float SLOWING = 0.85f, FASTEST_PART = 0.9f, STOPPED = 0.5f;
        // Where it is fastest, a swing from the side goes 30 degrees to the other side, and one from above goes
        // down. So what counts is where it would come past a little further ahead. That is in front of the
        // shoulder and about waist-high, for every kind of swing. Metres ahead, for the side and the height.
        private const float SIDE_AT = 3.5f, HEIGHT_AT = 1.5f;
        // Further to the side of where their body faces, they only bring the stick somewhere else.
        private const float WIDEST = 3.2f;
        // A swing has begun: m/s forward, or degrees of the aim within AIM_LEADS. The stick follows the aim a little later.
        private const float BEGUN = 3f, FLICK = 8f;

        private readonly List<(Vector3 hand, Vector3 speed)> steps = new List<(Vector3, Vector3)>();
        private readonly List<Vector2> aims = new List<Vector2>(); // of the last moments, the oldest first
        private Vector2 aimedFrom;
        private float top, covered, slowest;
        private float farthest; // ahead, on the far side
        private bool pulledBack, sure;
        private bool swungThrough; // until the stick rests: the end of a swing is no pull-back
        private Vector2 swungTo;   // degrees of the aim

        // The swing that threw the ball, as the thrower sees it: how fast it was (x to the right, y up, z the way
        // they throw), and where it goes, in metres to the right of the shoulder and above the feet.
        public Vector3 Speed { get; private set; }
        public Vector2 Goes { get; private set; }
        // The ball's velocity when nothing else guides it: about the way they face, to the side and up as they swing it.
        public Vector3 Throw => new Vector3(Goes.x / (2f * SIDE_AT), 0.4f * (Goes.y - 0.6f), 1f) * Speed.z;

        public bool IsUnderWay => top >= BEGUN || aims.Count > 0 && Vector2.Distance(aims[aims.Count - 1], aims[0]) >= FLICK;

        // The last swing was none that they may only have brought the stick back with (FAR_SIDE), and no slow one. If they
        // let go of the ball in such a one, it is a throw all the same.
        public bool IsSure => swungThrough;

        // They have swung it, and their hand still goes the same way.
        public bool MovesOn { get; private set; }

        // The ball has just got onto the stick, or they throw it somewhere else now.
        public void Reset()
        {
            aims.Clear();
            pulledBack = swungThrough = MovesOn = false;
            farthest = float.MinValue;
            StartOver();
        }

        private void StartOver()
        {
            steps.Clear();
            top = covered = 0f;
        }

        // For every physics step in which the ball is on the stick. True when they have just swung it.
        public bool Step(Player thrower, Vector3 ball, Quaternion forward)
        {
            Vector2 aim = thrower.PlayerInput.StickRaycastOriginAngleInput.ServerValue;
            aims.Add(aim);
            if (aims.Count * Time.fixedDeltaTime > AIM_LEADS) aims.RemoveAt(0);
            if (Vector2.Dot(aim - aims[0], swungTo) <= 0f) MovesOn = false;

            Quaternion seen = Quaternion.Inverse(forward);
            Vector3 shoulder = thrower.StickPositioner.RaycastOriginPosition;
            shoulder.y = thrower.PlayerBody.transform.position.y;
            Vector3 hand = seen * (ball - shoulder);
            Vector3 speed = seen * (thrower.Stick.Rigidbody.GetPointVelocity(ball) - thrower.PlayerBody.Rigidbody.linearVelocity);

            if (speed.magnitude < 1f) swungThrough = false;
            bool onFarSide = (thrower.Handedness == PlayerHandedness.Left ? hand.x : -hand.x) > FAR_SIDE;
            farthest = onFarSide && !swungThrough ? Mathf.Max(farthest, hand.z) : float.MinValue;
            pulledBack = onFarSide && !swungThrough && (pulledBack || farthest - hand.z > PULLED_BACK);

            if (speed.z < 1f || speed.z < top * STOPPED)
            {
                StartOver();
                return false;
            }

            if (steps.Count == 0)
            {
                aimedFrom = aims[0];
                slowest = onFarSide && !swungThrough ? SLOWEST_BACKHAND : SLOWEST;
                sure = !onFarSide || pulledBack;
            }
            steps.Add((hand, speed));
            covered += speed.z * Time.fixedDeltaTime;
            top = Mathf.Max(top, speed.z);
            if (top < slowest || covered < SHORTEST || speed.z > top * SLOWING) return false;

            bool swung = Vector2.Distance(aim, aimedFrom) >= AIM_MOVES
                && Read(Quaternion.Euler(0f, -thrower.PlayerBody.transform.eulerAngles.y, 0f) * forward);
            bool fast = top >= SLOWEST;
            swungThrough = swung && sure && fast;
            if (swung)
            {
                MovesOn = true;
                swungTo = aim - aimedFrom;
            }
            if (fast) StartOver();
            else if (swung) slowest = top + 0.1f; // it may still get faster
            return swung;
        }

        // toBody: from the way they throw to the way their body faces
        private bool Read(Quaternion toBody)
        {
            Vector3 hand = Vector3.zero;
            Speed = Vector3.zero;
            int count = 0;
            foreach (var step in steps)
            {
                if (step.speed.z < top * FASTEST_PART) continue;
                hand += step.hand;
                Speed += step.speed;
                count++;
            }
            hand /= count;
            Speed /= count;
            Goes = Ahead(hand, Speed);

            Vector3 before = toBody * Speed;
            return before.z > 1f && Mathf.Abs(Ahead(toBody * hand, before).x) <= WIDEST;
        }

        private static Vector2 Ahead(Vector3 hand, Vector3 speed) =>
            new Vector2(hand.x + SIDE_AT * speed.x / speed.z, hand.y + HEIGHT_AT * speed.y / speed.z);
    }
}
#endif
